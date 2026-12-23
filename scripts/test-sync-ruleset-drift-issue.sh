#!/usr/bin/env bash
# Regression tests for scripts/sync-ruleset-drift-issue.sh.
#
# Verifies that:
#   - A drift check with no existing issue creates the `ruleset-drift` label (when absent) and
#     opens exactly one tracking issue containing the diff, run URL, and `--apply` command.
#   - A repeat drift check with the same diff is a no-op (no duplicate issue, no body edit, no
#     comment spam).
#   - A repeat drift check with a changed diff updates the existing issue body and posts one
#     comment without opening a duplicate issue.
#   - A clean check (`--status 0`) posts a resolution comment noting live ruleset 16612368 matches
#     `.github/rulesets/main.json` and closes the open tracking issue.
#   - A subsequent clean check with no open issues is a clean no-op.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SCRIPT="$ROOT/scripts/sync-ruleset-drift-issue.sh"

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
    RULESET_ID="16612368" \
    RULESET_FILE=".github/rulesets/main.json" \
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

diff_v1="$tmp_dir/drift-v1.diff"
cat <<'DIFF' > "$diff_v1"
--- live:test/repo#16612368
+++ desired:.github/rulesets/main.json
@@ -1,2 +1,5 @@
+  "type": "merge_queue"
+  "context": "ci-gate"
+  "context": "conventional-commit"
DIFF

diff_v2="$tmp_dir/drift-v2.diff"
cat <<'DIFF' > "$diff_v2"
--- live:test/repo#16612368
+++ desired:.github/rulesets/main.json
@@ -1,2 +1,4 @@
+  "type": "merge_queue"
+  "context": "ci-gate"
DIFF

# 1. First drift creates label and opens exactly 1 issue with diff, run URL, and --apply command.
run_script --status 1 --diff-file "$diff_v1" --run-url "https://github.com/test/repo/actions/runs/1001" >/dev/null
assert_eq "label-created" "1" "$(jq 'length' "$state_dir/labels.json")"
assert_eq "issue-created-count" "1" "$(jq 'length' "$state_dir/issues.json")"
assert_eq "issue-state-open" "open" "$(jq -r '.[0].state' "$state_dir/issues.json")"
issue_body="$(jq -r '.[0].body' "$state_dir/issues.json")"
assert_contains "issue-body-diff" "$issue_body" '"type": "merge_queue"'
assert_contains "issue-body-run-url" "$issue_body" "https://github.com/test/repo/actions/runs/1001"
assert_contains "issue-body-apply-cmd" "$issue_body" "bash scripts/sync-main-ruleset.sh --apply"
assert_eq "no-comment-on-create" "0" "$(jq 'length' "$state_dir/comments.json")"

# 2. Repeat drift with identical diff does not create duplicates, edit body, or post comments.
calls_before="$(wc -l < "$state_dir/calls.log")"
run_script --status 1 --diff-file "$diff_v1" --run-url "https://github.com/test/repo/actions/runs/1002" >/dev/null
assert_eq "no-duplicate-issue" "1" "$(jq 'length' "$state_dir/issues.json")"
assert_eq "no-comment-same-diff" "0" "$(jq 'length' "$state_dir/comments.json")"
new_calls="$(tail -n +"$((calls_before + 1))" "$state_dir/calls.log")"
if [[ "$new_calls" == *"PATCH "* || "$new_calls" == *"POST "* ]]; then
  echo "FAIL [no-write-same-diff]: expected no PATCH/POST when diff is unchanged" >&2
  echo "$new_calls" >&2
  failed=$((failed + 1))
else
  passed=$((passed + 1))
fi

# 3. Repeat drift with changed diff updates issue body and posts 1 comment without duplicating issue.
run_script --status 1 --diff-file "$diff_v2" --run-url "https://github.com/test/repo/actions/runs/1003" >/dev/null
assert_eq "still-one-issue" "1" "$(jq 'length' "$state_dir/issues.json")"
assert_eq "one-update-comment" "1" "$(jq 'length' "$state_dir/comments.json")"
updated_body="$(jq -r '.[0].body' "$state_dir/issues.json")"
assert_contains "updated-body-run-url" "$updated_body" "https://github.com/test/repo/actions/runs/1003"
update_comment="$(jq -r '.[0].body' "$state_dir/comments.json")"
assert_contains "update-comment-run-url" "$update_comment" "https://github.com/test/repo/actions/runs/1003"

# 4. Clean check posts resolution comment and closes the open issue.
run_script --status 0 --run-url "https://github.com/test/repo/actions/runs/1004" >/dev/null
assert_eq "issue-closed" "closed" "$(jq -r '.[0].state' "$state_dir/issues.json")"
assert_eq "issue-closed-reason" "completed" "$(jq -r '.[0].state_reason' "$state_dir/issues.json")"
assert_eq "resolution-comment-count" "2" "$(jq 'length' "$state_dir/comments.json")"
res_comment="$(jq -r '.[1].body' "$state_dir/comments.json")"
assert_contains "resolution-comment-ruleset" "$res_comment" "16612368"
assert_contains "resolution-comment-file" "$res_comment" ".github/rulesets/main.json"

# 5. Subsequent clean check with no open issues is a no-op.
run_script --status 0 --run-url "https://github.com/test/repo/actions/runs/1005" >/dev/null
assert_eq "clean-noop-comments" "2" "$(jq 'length' "$state_dir/comments.json")"

if [ "$failed" -ne 0 ]; then
  echo "sync-ruleset-drift-issue tests failed: ${failed} failed, ${passed} passed" >&2
  exit 1
fi

echo "sync-ruleset-drift-issue regression tests passed (${passed} assertions) ✓"
