#!/usr/bin/env bash
# Regression tests for scripts/looping-apply-verification.sh.
#
# Verifies that:
#   - Passing verdicts with pr.create == true preserve fix.patch and .pr and pass
#     scripts/looping-validate-triage.sh --check-apply.
#   - Failing verdicts with allowlisted check names strip fix.patch, set .pr to {"create": false},
#     append the failure note (respecting the 32000-character body limit), and pass
#     scripts/looping-validate-triage.sh --check-apply.
#   - Skipped verdicts with pr.create == false / pr == null succeed without mutating artifacts.
#   - Unrecognized verdicts, unknown check names, invalid JSON, duplicate check names, and
#     contradictory verdicts fail closed with a non-zero exit code.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
APPLY_SCRIPT="$ROOT/scripts/looping-apply-verification.sh"
VALIDATE_SCRIPT="$ROOT/scripts/looping-validate-triage.sh"
REPORT_ID="lp_abc2345678"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

passed=0
failed=0

# Build a minimal valid new-file patch that applies cleanly to any checkout.
sample_patch="$tmp_dir/sample.patch"
cat <<'PATCH' > "$sample_patch"
diff --git a/frontend/src/looping-test-fixture.txt b/frontend/src/looping-test-fixture.txt
new file mode 100644
--- /dev/null
+++ b/frontend/src/looping-test-fixture.txt
@@ -0,0 +1 @@
+looping test patch
PATCH

write_pr_fixture() {
  local dir="$1"
  local body="${2:-Root cause identified for ${REPORT_ID}.}"
  mkdir -p "$dir"
  cp "$sample_patch" "$dir/fix.patch"
  jq -n \
    --arg id "$REPORT_ID" \
    --arg body "$body" \
    '{
      reportId: $id,
      status: "done",
      summary: "Fixed issue in README",
      issue: {
        title: "Sample issue",
        body: $body,
        labels: ["looping", "bug"]
      },
      pr: {
        create: true,
        slug: "sample-fix",
        title: "fix: sample fix",
        body: "Fixes the sample issue."
      }
    }' > "$dir/triage-result.json"
}

write_issue_only_fixture() {
  local dir="$1"
  local pr_mode="$2" # "false" or "null"
  mkdir -p "$dir"
  : > "$dir/fix.patch"
  if [[ "$pr_mode" == "null" ]]; then
    jq -n --arg id "$REPORT_ID" '{
      reportId: $id,
      status: "done",
      summary: "Investigated issue",
      issue: {
        title: "Sample issue",
        body: ("Investigation notes for " + $id),
        labels: ["looping"]
      },
      pr: null
    }' > "$dir/triage-result.json"
  else
    jq -n --arg id "$REPORT_ID" '{
      reportId: $id,
      status: "done",
      summary: "Investigated issue",
      issue: {
        title: "Sample issue",
        body: ("Investigation notes for " + $id),
        labels: ["looping"]
      },
      pr: { create: false }
    }' > "$dir/triage-result.json"
  fi
}

expect_pass() {
  local name="$1"
  local dir="$2"
  local verdict="$3"
  local checks_json="$4"
  local output=""

  if ! output="$(bash "$APPLY_SCRIPT" "$dir" "$verdict" "$checks_json" 2>&1)"; then
    echo "FAIL [$name]: expected success, got failure" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return 1
  fi

  if ! output="$(cd "$ROOT" && bash "$VALIDATE_SCRIPT" --check-apply "$dir" "$REPORT_ID" 2>&1)"; then
    echo "FAIL [$name]: post-verdict looping-validate-triage.sh --check-apply failed" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return 1
  fi

  passed=$((passed + 1))
}

expect_fail() {
  local name="$1"
  local dir="$2"
  local verdict="$3"
  local checks_json="$4"
  local expected_pattern="$5"
  local output=""
  local status=0

  if output="$(bash "$APPLY_SCRIPT" "$dir" "$verdict" "$checks_json" 2>&1)"; then
    status=0
  else
    status=$?
  fi

  if [[ "$status" -eq 0 ]]; then
    echo "FAIL [$name]: expected non-zero exit, got 0" >&2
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

# --- Passing scenarios ---

dir="$tmp_dir/pass-pr"
write_pr_fixture "$dir"
if expect_pass "pass-pr" "$dir" "true" "[]"; then
  if [[ ! -s "$dir/fix.patch" ]] || [[ "$(jq -r '.pr.create' "$dir/triage-result.json")" != "true" ]]; then
    echo "FAIL [pass-pr]: fix.patch or .pr.create was unexpectedly altered" >&2
    failed=$((failed + 1))
  fi
fi

dir="$tmp_dir/fail-single-check"
write_pr_fixture "$dir"
if expect_pass "fail-single-check" "$dir" "false" '["bash frontend/scripts/ci-checks.sh"]'; then
  if [[ -s "$dir/fix.patch" ]]; then
    echo "FAIL [fail-single-check]: fix.patch was not stripped" >&2
    failed=$((failed + 1))
  fi
  if [[ "$(jq -c '.pr' "$dir/triage-result.json")" != '{"create":false}' ]]; then
    echo "FAIL [fail-single-check]: .pr was not downgraded to {\"create\":false}" >&2
    failed=$((failed + 1))
  fi
  if ! jq -e '.issue.body | contains("Automated draft PR was skipped because patch verification failed (bash frontend/scripts/ci-checks.sh).")' "$dir/triage-result.json" >/dev/null; then
    echo "FAIL [fail-single-check]: expected failure note missing from .issue.body" >&2
    failed=$((failed + 1))
  fi
fi

dir="$tmp_dir/fail-dotnet-check"
write_pr_fixture "$dir"
dotnet_check='["dotnet test MusicHoarder.Api.Tests/MusicHoarder.Api.Tests.csproj -c Release --filter \"FullyQualifiedName!~MusicHoarder.Api.Tests.Invariants\""]'
if expect_pass "fail-dotnet-check" "$dir" "false" "$dotnet_check"; then
  if [[ -s "$dir/fix.patch" ]]; then
    echo "FAIL [fail-dotnet-check]: fix.patch was not stripped" >&2
    failed=$((failed + 1))
  fi
  if ! jq -e '.issue.body | contains("Automated draft PR was skipped because patch verification failed (dotnet test MusicHoarder.Api.Tests/MusicHoarder.Api.Tests.csproj -c Release --filter \"FullyQualifiedName!~MusicHoarder.Api.Tests.Invariants\").")' "$dir/triage-result.json" >/dev/null; then
    echo "FAIL [fail-dotnet-check]: expected failure note missing from .issue.body" >&2
    failed=$((failed + 1))
  fi
fi

dir="$tmp_dir/fail-mobile-checks"
write_pr_fixture "$dir"
mobile_checks='["bun --cwd mobile run check","bun --cwd mobile run lint","bun --cwd mobile run test"]'
if expect_pass "fail-mobile-checks" "$dir" "false" "$mobile_checks"; then
  if [[ -s "$dir/fix.patch" ]]; then
    echo "FAIL [fail-mobile-checks]: fix.patch was not stripped" >&2
    failed=$((failed + 1))
  fi
  if ! jq -e '.issue.body | contains("Automated draft PR was skipped because patch verification failed (bun --cwd mobile run check, bun --cwd mobile run lint, bun --cwd mobile run test).")' "$dir/triage-result.json" >/dev/null; then
    echo "FAIL [fail-mobile-checks]: expected failure note missing from .issue.body" >&2
    failed=$((failed + 1))
  fi
fi

dir="$tmp_dir/fail-spotiflac-checks"
write_pr_fixture "$dir"
spotiflac_checks='["ruff check sidecars/spotiflac","ruff format --check sidecars/spotiflac","mypy sidecars/spotiflac","python -m unittest discover -s sidecars/spotiflac -p \"test_*.py\" -v"]'
if expect_pass "fail-spotiflac-checks" "$dir" "false" "$spotiflac_checks"; then
  if [[ -s "$dir/fix.patch" ]]; then
    echo "FAIL [fail-spotiflac-checks]: fix.patch was not stripped" >&2
    failed=$((failed + 1))
  fi
  if ! jq -e '.issue.body | contains("Automated draft PR was skipped because patch verification failed (ruff check sidecars/spotiflac, ruff format --check sidecars/spotiflac, mypy sidecars/spotiflac, python -m unittest discover -s sidecars/spotiflac -p \"test_*.py\" -v).")' "$dir/triage-result.json" >/dev/null; then
    echo "FAIL [fail-spotiflac-checks]: expected failure note missing from .issue.body" >&2
    failed=$((failed + 1))
  fi
fi

dir="$tmp_dir/fail-all-checks-long-body"
# shellcheck disable=SC2016 # the backticks are Markdown, not a command
long_body="$(python3 -c 'print("x" * 31950 + "\n\n<sub>Looping report `lp_abc2345678`</sub>")')"
write_pr_fixture "$dir" "$long_body"
all_checks='["bash frontend/scripts/ci-checks.sh","dotnet test MusicHoarder.Api.Tests/MusicHoarder.Api.Tests.csproj -c Release --filter \"FullyQualifiedName!~MusicHoarder.Api.Tests.Invariants\"","bun --cwd mobile run check","bun --cwd mobile run lint","bun --cwd mobile run test","ruff check sidecars/spotiflac","ruff format --check sidecars/spotiflac","mypy sidecars/spotiflac","python -m unittest discover -s sidecars/spotiflac -p \"test_*.py\" -v"]'
if expect_pass "fail-all-checks-long-body" "$dir" "false" "$all_checks"; then
  body_len="$(jq -r '.issue.body | length' "$dir/triage-result.json")"
  if [[ "$body_len" -gt 32000 ]]; then
    echo "FAIL [fail-all-checks-long-body]: .issue.body exceeded 32000 chars (${body_len})" >&2
    failed=$((failed + 1))
  fi
  if ! jq -e '.issue.body | contains("Looping report `lp_abc2345678`")' "$dir/triage-result.json" >/dev/null; then
    echo "FAIL [fail-all-checks-long-body]: the report line was cut from .issue.body" >&2
    failed=$((failed + 1))
  fi
  if ! jq -e '.issue.body | endswith("Automated draft PR was skipped because patch verification failed (bash frontend/scripts/ci-checks.sh, dotnet test MusicHoarder.Api.Tests/MusicHoarder.Api.Tests.csproj -c Release --filter \"FullyQualifiedName!~MusicHoarder.Api.Tests.Invariants\", bun --cwd mobile run check, bun --cwd mobile run lint, bun --cwd mobile run test, ruff check sidecars/spotiflac, ruff format --check sidecars/spotiflac, mypy sidecars/spotiflac, python -m unittest discover -s sidecars/spotiflac -p \"test_*.py\" -v).")' "$dir/triage-result.json" >/dev/null; then
    echo "FAIL [fail-all-checks-long-body]: expected failure note missing from truncated .issue.body" >&2
    failed=$((failed + 1))
  fi
fi

dir="$tmp_dir/skipped-pr-false"
write_issue_only_fixture "$dir" "false"
expect_pass "skipped-pr-false" "$dir" "skipped" "[]"

dir="$tmp_dir/skipped-pr-null"
write_issue_only_fixture "$dir" "null"
expect_pass "skipped-pr-null" "$dir" "skipped" "[]"

# --- Fail-closed scenarios ---

dir="$tmp_dir/fail-skipped-when-pr-true"
write_pr_fixture "$dir"
expect_fail "fail-skipped-when-pr-true" "$dir" "skipped" "[]" "Verification was skipped"

dir="$tmp_dir/fail-empty-verdict"
write_pr_fixture "$dir"
expect_fail "fail-empty-verdict" "$dir" "" "[]" "Unrecognized verification_passed verdict"

dir="$tmp_dir/fail-unknown-verdict"
write_pr_fixture "$dir"
expect_fail "fail-unknown-verdict" "$dir" "maybe" "[]" "Unrecognized verification_passed verdict"

dir="$tmp_dir/fail-unfiltered-dotnet-check"
write_pr_fixture "$dir"
expect_fail "fail-unfiltered-dotnet-check" "$dir" "false" '["dotnet test MusicHoarder.Api.Tests/MusicHoarder.Api.Tests.csproj"]' "Invalid or unrecognized failed_checks"

dir="$tmp_dir/fail-unknown-check"
write_pr_fixture "$dir"
expect_fail "fail-unknown-check" "$dir" "false" '["rm -rf /"]' "Invalid or unrecognized failed_checks"

dir="$tmp_dir/fail-mixed-checks"
write_pr_fixture "$dir"
expect_fail "fail-mixed-checks" "$dir" "false" '["bash frontend/scripts/ci-checks.sh","evil command"]' "Invalid or unrecognized failed_checks"

dir="$tmp_dir/fail-duplicate-checks"
write_pr_fixture "$dir"
expect_fail "fail-duplicate-checks" "$dir" "false" '["bash frontend/scripts/ci-checks.sh","bash frontend/scripts/ci-checks.sh"]' "Invalid or unrecognized failed_checks"

dir="$tmp_dir/fail-invalid-json"
write_pr_fixture "$dir"
expect_fail "fail-invalid-json" "$dir" "false" "not-json" "Invalid or unrecognized failed_checks"

dir="$tmp_dir/fail-non-array-json"
write_pr_fixture "$dir"
expect_fail "fail-non-array-json" "$dir" "false" '{"check":"bash frontend/scripts/ci-checks.sh"}' "Invalid or unrecognized failed_checks"

dir="$tmp_dir/fail-true-with-failures"
write_pr_fixture "$dir"
expect_fail "fail-true-with-failures" "$dir" "true" '["bash frontend/scripts/ci-checks.sh"]' "Contradictory verification verdict"

dir="$tmp_dir/fail-false-with-empty-failures"
write_pr_fixture "$dir"
expect_fail "fail-false-with-empty-failures" "$dir" "false" "[]" "Contradictory verification verdict"

dir="$tmp_dir/fail-skipped-with-failures"
write_issue_only_fixture "$dir" "false"
expect_fail "fail-skipped-with-failures" "$dir" "skipped" '["bash frontend/scripts/ci-checks.sh"]' "Contradictory verification verdict"

dir="$tmp_dir/fail-true-when-pr-false"
write_issue_only_fixture "$dir" "false"
expect_fail "fail-true-when-pr-false" "$dir" "true" "[]" "Unexpected verification_passed='true'"

dir="$tmp_dir/fail-false-when-pr-false"
write_issue_only_fixture "$dir" "false"
expect_fail "fail-false-when-pr-false" "$dir" "false" '["bash frontend/scripts/ci-checks.sh"]' "Unexpected verification_passed='false'"

if [[ "$failed" -gt 0 ]]; then
  echo "looping-apply-verification regression tests: ${passed} passed, ${failed} failed" >&2
  exit 1
fi

echo "looping-apply-verification regression tests passed ✓ (${passed} cases)"
