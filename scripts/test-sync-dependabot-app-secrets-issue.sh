#!/usr/bin/env bash
# Regression tests for scripts/sync-dependabot-app-secrets-issue.sh.
#
# Verifies that:
#   - Missing Dependabot App secrets with no open issue creates the `dependabot-app-secrets` label
#     (when absent) and opens exactly one tracking issue containing the single-repository GitHub App
#     permissions, Dependabot secret names, and workflow run link.
#   - A repeat run with the same missing-secrets state (even from a different PR/category/run) is a
#     strict no-op (no duplicate issue, no body edit, no comment spam).
#   - A change in missing-secrets state (e.g., one secret configured, one still missing) updates the
#     existing issue body and posts one comment without opening a duplicate issue.
#   - A configured run (`configured: true`) posts a resolution comment linking the workflow run and
#     closes the open tracking issue with `state_reason: "completed"`.
#   - A subsequent configured run with no open issues is a clean no-op.
#   - Malformed or non-boolean status JSON artifacts are rejected without invoking `gh`.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SCRIPT="$ROOT/scripts/sync-dependabot-app-secrets-issue.sh"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

mock_bin="$tmp_dir/bin"
state_dir="$tmp_dir/state"
mkdir -p "$mock_bin" "$state_dir"

echo '[]' > "$state_dir/issues.json"
echo '[]' > "$state_dir/labels.json"
echo '[]' > "$state_dir/comments.json"
echo '0' > "$state_dir/next_issue_number"
: > "$state_dir/calls.log"

cat <<'EOF' > "$mock_bin/gh"
#!/usr/bin/env bash
set -euo pipefail

state_dir="${MOCK_STATE_DIR:?}"
if [ "$#" -lt 1 ] || [ "$1" != "api" ]; then
  echo "unexpected gh subcommand: $*" >&2
  exit 1
fi
shift

method="GET"
endpoint=""
input_file=""

while [ "$#" -gt 0 ]; do
  case "$1" in
    --method)
      method="$2"
      shift 2
      ;;
    -H)
      shift 2
      ;;
    --input)
      input_file="$2"
      shift 2
      ;;
    *)
      endpoint="$1"
      shift
      ;;
  esac
done

body=""
if [ "$input_file" = "-" ]; then
  body="$(cat)"
elif [ -n "$input_file" ]; then
  body="$(<"$input_file")"
fi

printf '%s %s\n' "$method" "$endpoint" >> "$state_dir/calls.log"

case "${method} ${endpoint}" in
  "GET repos/test/repo/labels/"*)
    label="${endpoint#repos/test/repo/labels/}"
    if jq -e --arg name "$label" 'any(.[]; .name == $name)' "$state_dir/labels.json" >/dev/null; then
      jq --arg name "$label" '.[] | select(.name == $name)' "$state_dir/labels.json"
    else
      exit 1
    fi
    ;;
  "POST repos/test/repo/labels")
    jq --argjson item "$body" '. + [$item]' "$state_dir/labels.json" > "$state_dir/labels.json.tmp"
    mv "$state_dir/labels.json.tmp" "$state_dir/labels.json"
    printf '%s\n' "$body"
    ;;
  "GET repos/test/repo/issues?state=open&labels="*)
    jq '[.[] | select(.state == "open")]' "$state_dir/issues.json"
    ;;
  "POST repos/test/repo/issues")
    num="$(<"$state_dir/next_issue_number")"
    num=$((num + 1))
    printf '%s' "$num" > "$state_dir/next_issue_number"
    new_issue="$(jq -n --argjson n "$num" --argjson p "$body" '$p + {number: $n, state: "open"}')"
    jq --argjson item "$new_issue" '. + [$item]' "$state_dir/issues.json" > "$state_dir/issues.json.tmp"
    mv "$state_dir/issues.json.tmp" "$state_dir/issues.json"
    printf '%s\n' "$new_issue"
    ;;
  "PATCH repos/test/repo/issues/"*)
    num="${endpoint#repos/test/repo/issues/}"
    jq --argjson n "$num" --argjson p "$body" \
      'map(if .number == $n then . + $p else . end)' \
      "$state_dir/issues.json" > "$state_dir/issues.json.tmp"
    mv "$state_dir/issues.json.tmp" "$state_dir/issues.json"
    jq --argjson n "$num" '.[] | select(.number == $n)' "$state_dir/issues.json"
    ;;
  "POST repos/test/repo/issues/"*"/comments")
    num="${endpoint#repos/test/repo/issues/}"
    num="${num%/comments}"
    new_comment="$(jq -n --argjson n "$num" --argjson p "$body" '{issue_number: $n, body: $p.body}')"
    jq --argjson item "$new_comment" '. + [$item]' "$state_dir/comments.json" > "$state_dir/comments.json.tmp"
    mv "$state_dir/comments.json.tmp" "$state_dir/comments.json"
    printf '%s\n' "$new_comment"
    ;;
  *)
    echo "unexpected mock gh api call: ${method} ${endpoint}" >&2
    exit 1
    ;;
esac
EOF
chmod +x "$mock_bin/gh"

passed=0
failed=0

run_script() {
  PATH="$mock_bin:$PATH" \
    MOCK_STATE_DIR="$state_dir" \
    REPO="test/repo" \
    bash "$SCRIPT" "$@"
}

assert_eq() {
  local name="$1"
  local expected="$2"
  local actual="$3"
  if [ "$expected" != "$actual" ]; then
    echo "FAIL [$name]: expected '$expected', got '$actual'" >&2
    failed=$((failed + 1))
    return 1
  fi
  passed=$((passed + 1))
}

assert_contains() {
  local name="$1"
  local haystack="$2"
  local needle="$3"
  if [[ "$haystack" != *"$needle"* ]]; then
    echo "FAIL [$name]: expected text to contain '$needle'" >&2
    echo "--- actual ---" >&2
    echo "$haystack" >&2
    failed=$((failed + 1))
    return 1
  fi
  passed=$((passed + 1))
}

assert_invalid_status() {
  local name="$1"
  local payload="$2"
  local invalid_file="$tmp_dir/invalid-${name}.json"
  local calls_before=""
  local calls_after=""

  printf '%s\n' "$payload" > "$invalid_file"
  calls_before="$(wc -l < "$state_dir/calls.log")"

  if run_script --status-file "$invalid_file" >/dev/null 2>&1; then
    echo "FAIL [invalid:${name}]: expected non-zero exit code" >&2
    failed=$((failed + 1))
    return
  fi

  calls_after="$(wc -l < "$state_dir/calls.log")"
  assert_eq "invalid-${name}-no-gh-calls" "$calls_before" "$calls_after"
}

status_both_missing_eligible="$tmp_dir/both-missing-eligible.json"
cat <<'JSON' > "$status_both_missing_eligible"
{"configured":false,"has_app_id":false,"has_private_key":false,"category":"eligible","pr_number":1513}
JSON

status_both_missing_breaking="$tmp_dir/both-missing-breaking.json"
cat <<'JSON' > "$status_both_missing_breaking"
{"configured":false,"has_app_id":false,"has_private_key":false,"category":"breaking","pr_number":1536}
JSON

status_partial_missing="$tmp_dir/partial-missing.json"
cat <<'JSON' > "$status_partial_missing"
{"configured":false,"has_app_id":true,"has_private_key":false,"category":"eligible","pr_number":1540}
JSON

status_configured="$tmp_dir/configured.json"
cat <<'JSON' > "$status_configured"
{"configured":true,"has_app_id":true,"has_private_key":true,"category":"eligible","pr_number":1541}
JSON

# 1. First missing-secrets run creates label and opens exactly 1 issue with setup instructions.
run_script --status-file "$status_both_missing_eligible" --run-url "https://github.com/test/repo/actions/runs/2001" >/dev/null
assert_eq "label-created" "1" "$(jq 'length' "$state_dir/labels.json")"
assert_eq "label-name" "dependabot-app-secrets" "$(jq -r '.[0].name' "$state_dir/labels.json")"
assert_eq "issue-created-count" "1" "$(jq 'length' "$state_dir/issues.json")"
assert_eq "issue-state-open" "open" "$(jq -r '.[0].state' "$state_dir/issues.json")"
issue_body="$(jq -r '.[0].body' "$state_dir/issues.json")"
assert_contains "issue-body-contents-perm" "$issue_body" "Contents: Read and write"
assert_contains "issue-body-pr-perm" "$issue_body" "Pull requests: Read and write"
assert_contains "issue-body-single-repo" "$issue_body" "single-repository installation"
assert_contains "issue-body-app-id-secret" "$issue_body" "AUTO_MERGE_APP_ID"
assert_contains "issue-body-private-key-secret" "$issue_body" "AUTO_MERGE_APP_PRIVATE_KEY"
assert_contains "issue-body-dependabot-settings" "$issue_body" "Settings > Secrets and variables > Dependabot"
assert_contains "issue-body-run-url" "$issue_body" "https://github.com/test/repo/actions/runs/2001"
assert_contains "issue-body-pr-number" "$issue_body" "#1513"
assert_eq "no-comment-on-create" "0" "$(jq 'length' "$state_dir/comments.json")"

# 2. Repeat run with identical missing-secrets state (different PR/category/run) is a strict no-op.
calls_before="$(wc -l < "$state_dir/calls.log")"
run_script --status-file "$status_both_missing_breaking" --run-url "https://github.com/test/repo/actions/runs/2002" >/dev/null
assert_eq "no-duplicate-issue" "1" "$(jq 'length' "$state_dir/issues.json")"
assert_eq "no-comment-same-state" "0" "$(jq 'length' "$state_dir/comments.json")"
new_calls="$(tail -n +"$((calls_before + 1))" "$state_dir/calls.log")"
if [[ "$new_calls" == *"PATCH "* || "$new_calls" == *"POST "* ]]; then
  echo "FAIL [no-write-same-state]: expected no PATCH/POST when secret state is unchanged" >&2
  echo "$new_calls" >&2
  failed=$((failed + 1))
else
  passed=$((passed + 1))
fi

# 3. Partial configuration change updates issue body and posts 1 comment without duplicating issue.
run_script --status-file "$status_partial_missing" --run-url "https://github.com/test/repo/actions/runs/2003" >/dev/null
assert_eq "still-one-issue" "1" "$(jq 'length' "$state_dir/issues.json")"
assert_eq "one-update-comment" "1" "$(jq 'length' "$state_dir/comments.json")"
updated_body="$(jq -r '.[0].body' "$state_dir/issues.json")"
assert_contains "updated-body-app-id-configured" "$updated_body" "\`AUTO_MERGE_APP_ID\`: **configured**"
assert_contains "updated-body-key-missing" "$updated_body" "\`AUTO_MERGE_APP_PRIVATE_KEY\`: **missing**"
assert_contains "updated-body-run-url" "$updated_body" "https://github.com/test/repo/actions/runs/2003"
update_comment="$(jq -r '.[0].body' "$state_dir/comments.json")"
assert_contains "update-comment-run-url" "$update_comment" "https://github.com/test/repo/actions/runs/2003"

# 4. Configured run posts resolution comment and closes the open issue with state_reason=completed.
run_script --status-file "$status_configured" --run-url "https://github.com/test/repo/actions/runs/2004" >/dev/null
assert_eq "issue-closed" "closed" "$(jq -r '.[0].state' "$state_dir/issues.json")"
assert_eq "issue-closed-reason" "completed" "$(jq -r '.[0].state_reason' "$state_dir/issues.json")"
assert_eq "resolution-comment-count" "2" "$(jq 'length' "$state_dir/comments.json")"
res_comment="$(jq -r '.[1].body' "$state_dir/comments.json")"
assert_contains "resolution-comment-run-url" "$res_comment" "https://github.com/test/repo/actions/runs/2004"
assert_contains "resolution-comment-secrets" "$res_comment" "AUTO_MERGE_APP_ID"

# 5. Subsequent configured run with no open issues is a clean no-op.
run_script --status-file "$status_configured" --run-url "https://github.com/test/repo/actions/runs/2005" >/dev/null
assert_eq "configured-noop-comments" "2" "$(jq 'length' "$state_dir/comments.json")"

# 6. Invalid / non-boolean status JSON artifacts are rejected without calling gh.
assert_invalid_status "string-boolean" '{"configured":"false","has_app_id":false,"has_private_key":false,"category":"eligible","pr_number":1}'
assert_invalid_status "inconsistent-configured" '{"configured":true,"has_app_id":true,"has_private_key":false,"category":"eligible","pr_number":1}'
assert_invalid_status "bad-category" '{"configured":false,"has_app_id":false,"has_private_key":false,"category":"other","pr_number":1}'
assert_invalid_status "bad-pr-number" '{"configured":false,"has_app_id":false,"has_private_key":false,"category":"eligible","pr_number":"1513"}'
assert_invalid_status "not-json" 'not valid json'

if [ "$failed" -ne 0 ]; then
  echo "sync-dependabot-app-secrets-issue tests failed: ${failed} failed, ${passed} passed" >&2
  exit 1
fi

echo "sync-dependabot-app-secrets-issue regression tests passed (${passed} assertions) ✓"
