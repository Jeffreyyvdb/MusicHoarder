#!/usr/bin/env bash
# Regression tests for the `Prune pr-<n> GHCR image versions` step in
# `.github/workflows/pr-preview.yml`.
#
# Extracts the inline bash step directly from the workflow and verifies:
#   - Versions tagged exclusively with `pr-<n>` are deleted.
#   - Versions sharing `pr-<n>` with `:edge`, `:latest`, `:sha-*`, or another `pr-<m>` tag are
#     preserved and emit a `::notice::` explaining why they were skipped.
#   - Untagged versions (empty, null, or missing `.metadata.container.tags`, or null `.metadata`),
#     unrelated tags, and prefix-similar tags (`pr-420` for `PR=42`) are ignored without error.
#   - Paginated multi-array `gh api --paginate` output is processed across all pages.
#   - Non-array JSON error payloads and non-zero `gh api` list exits do not abort pruning of
#     remaining packages.
#   - Best-effort delete failures log a notice and continue deleting remaining versions.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WORKFLOW="$ROOT/.github/workflows/pr-preview.yml"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

# Extract the `run: |` block of the `Prune pr-<n> GHCR image versions` step with common
# indentation stripped.
STEP_SCRIPT="$tmp_dir/prune-ghcr.sh"
awk '
  /^[[:space:]]*-[[:space:]]*name:[[:space:]]*Prune pr-<n> GHCR image versions[[:space:]]*$/ {
    in_step = 1
    next
  }
  in_step && /^[[:space:]]*run:[[:space:]]*\|[[:space:]]*$/ {
    in_run = 1
    indent = -1
    next
  }
  in_run {
    if ($0 ~ /^[[:space:]]*$/) {
      print ""
      next
    }
    match($0, /^[[:space:]]*/)
    if (indent == -1) {
      indent = RLENGTH
    }
    if (RLENGTH < indent) {
      exit
    }
    print substr($0, indent + 1)
  }
' "$WORKFLOW" > "$STEP_SCRIPT"

if [[ ! -s "$STEP_SCRIPT" ]]; then
  echo "FAIL: could not extract Prune pr-<n> GHCR image versions step from $WORKFLOW" >&2
  exit 1
fi

mock_bin="$tmp_dir/bin"
mkdir -p "$mock_bin"

cat <<'EOF' > "$mock_bin/gh"
#!/usr/bin/env bash
set -euo pipefail

state_dir="${MOCK_STATE_DIR:?}"
if [[ "$#" -lt 1 || "$1" != "api" ]]; then
  echo "unexpected gh subcommand: $*" >&2
  exit 1
fi
shift

method="GET"
endpoint=""

while [[ "$#" -gt 0 ]]; do
  case "$1" in
    --paginate)
      shift
      ;;
    -X)
      method="$2"
      shift 2
      ;;
    *)
      endpoint="$1"
      shift
      ;;
  esac
done

printf '%s %s\n' "$method" "$endpoint" >> "$state_dir/calls.log"

case "$method" in
  GET)
    case "$endpoint" in
      "/users/testowner/packages/container/musichoarder%2Fapi/versions")
        if [[ -f "$state_dir/fail-api-list" ]]; then
          echo "simulated API list error" >&2
          exit 1
        fi
        cat "$state_dir/api-versions.json"
        ;;
      "/users/testowner/packages/container/musichoarder%2Ffrontend/versions")
        if [[ -f "$state_dir/fail-frontend-list" ]]; then
          echo "simulated frontend list error" >&2
          exit 1
        fi
        cat "$state_dir/frontend-versions.json"
        ;;
      *)
        echo "unexpected GET endpoint: $endpoint" >&2
        exit 1
        ;;
    esac
    ;;
  DELETE)
    printf '%s\n' "$endpoint" >> "$state_dir/deletes.log"
    if [[ -f "$state_dir/fail-delete-id" ]]; then
      fail_id="$(cat "$state_dir/fail-delete-id")"
      if [[ "$endpoint" == *"/${fail_id}" ]]; then
        echo "simulated DELETE error for ${fail_id}" >&2
        exit 1
      fi
    fi
    ;;
  *)
    echo "unexpected HTTP method: $method" >&2
    exit 1
    ;;
esac
EOF
chmod +x "$mock_bin/gh"

passed=0
failed=0

reset_state() {
  local dir="$1"
  rm -rf "$dir"
  mkdir -p "$dir"
  : > "$dir/calls.log"
  : > "$dir/deletes.log"
}

assert_eq() {
  local name="$1"
  local expected="$2"
  local actual="$3"
  if [[ "$actual" != "$expected" ]]; then
    echo "FAIL [$name]: expected:" >&2
    printf '%s\n' "$expected" >&2
    echo "got:" >&2
    printf '%s\n' "$actual" >&2
    failed=$((failed + 1))
    return 1
  fi
  return 0
}

assert_contains() {
  local name="$1"
  local needle="$2"
  local haystack="$3"
  if [[ "$haystack" != *"$needle"* ]]; then
    echo "FAIL [$name]: expected output to contain: $needle" >&2
    echo "actual output:" >&2
    printf '%s\n' "$haystack" >&2
    failed=$((failed + 1))
    return 1
  fi
  return 0
}

assert_not_contains() {
  local name="$1"
  local needle="$2"
  local haystack="$3"
  if [[ "$haystack" == *"$needle"* ]]; then
    echo "FAIL [$name]: output unexpectedly contained: $needle" >&2
    echo "actual output:" >&2
    printf '%s\n' "$haystack" >&2
    failed=$((failed + 1))
    return 1
  fi
  return 0
}

run_step() {
  local state_dir="$1"
  local pr="$2"
  PATH="$mock_bin:$PATH" \
    MOCK_STATE_DIR="$state_dir" \
    PR="$pr" \
    OWNER="testowner" \
    bash "$STEP_SCRIPT" 2>&1
}

# Case 1: Exclusive pr-<n> deleted; shared tags (:edge, :latest, :sha-*, another pr-<m>) preserved
# with notice; untagged/null/missing-tags and unrelated/prefix-similar tags ignored safely.
case1="$tmp_dir/case1"
reset_state "$case1"
cat <<'EOF' > "$case1/api-versions.json"
[
  {"id": 101, "metadata": {"container": {"tags": ["pr-42"]}}},
  {"id": 102, "metadata": {"container": {"tags": ["pr-42", "edge"]}}},
  {"id": 103, "metadata": {"container": {"tags": ["pr-42", "latest"]}}},
  {"id": 104, "metadata": {"container": {"tags": ["pr-42", "sha-deadbeef"]}}},
  {"id": 105, "metadata": {"container": {"tags": ["pr-42", "pr-43"]}}},
  {"id": 106, "metadata": {"container": {"tags": ["pr-420"]}}},
  {"id": 107, "metadata": {"container": {"tags": ["edge", "latest"]}}},
  {"id": 108, "metadata": {"container": {"tags": []}}},
  {"id": 109, "metadata": {"container": {"tags": null}}},
  {"id": 110, "metadata": {"container": {}}},
  {"id": 111, "metadata": null}
]
EOF
cat <<'EOF' > "$case1/frontend-versions.json"
[
  {"id": 201, "metadata": {"container": {"tags": ["pr-42"]}}},
  {"id": 202, "metadata": {"container": {"tags": ["pr-42", "edge"]}}}
]
EOF

out1="$(run_step "$case1" "42")"
deletes1="$(cat "$case1/deletes.log")"
expected_deletes1=$'/users/testowner/packages/container/musichoarder%2Fapi/versions/101\n/users/testowner/packages/container/musichoarder%2Ffrontend/versions/201'
if assert_eq "case1-deletes" "$expected_deletes1" "$deletes1" \
  && assert_contains "case1-skip-edge" "::notice::Skipping musichoarder/api version 102: shares tag pr-42 with other tags (pr-42,edge)" "$out1" \
  && assert_contains "case1-skip-latest" "::notice::Skipping musichoarder/api version 103: shares tag pr-42 with other tags (pr-42,latest)" "$out1" \
  && assert_contains "case1-skip-sha" "::notice::Skipping musichoarder/api version 104: shares tag pr-42 with other tags (pr-42,sha-deadbeef)" "$out1" \
  && assert_contains "case1-skip-other-pr" "::notice::Skipping musichoarder/api version 105: shares tag pr-42 with other tags (pr-42,pr-43)" "$out1" \
  && assert_contains "case1-skip-frontend-edge" "::notice::Skipping musichoarder/frontend version 202: shares tag pr-42 with other tags (pr-42,edge)" "$out1" \
  && assert_not_contains "case1-no-notice-106" "version 106" "$out1" \
  && assert_not_contains "case1-no-notice-109" "version 109" "$out1" \
  && assert_not_contains "case1-no-notice-110" "version 110" "$out1" \
  && assert_not_contains "case1-no-notice-111" "version 111" "$out1"; then
  passed=$((passed + 1))
fi

# Case 2: Paginated multi-array output from `gh api --paginate` handles all pages.
case2="$tmp_dir/case2"
reset_state "$case2"
cat <<'EOF' > "$case2/api-versions.json"
[{"id": 301, "metadata": {"container": {"tags": ["pr-7"]}}}]
[{"id": 302, "metadata": {"container": {"tags": ["pr-7"]}}}, {"id": 303, "metadata": {"container": {"tags": ["pr-7", "latest"]}}}]
EOF
echo '[]' > "$case2/frontend-versions.json"

out2="$(run_step "$case2" "7")"
deletes2="$(cat "$case2/deletes.log")"
expected_deletes2=$'/users/testowner/packages/container/musichoarder%2Fapi/versions/301\n/users/testowner/packages/container/musichoarder%2Fapi/versions/302'
if assert_eq "case2-paginated-deletes" "$expected_deletes2" "$deletes2" \
  && assert_contains "case2-paginated-skip" "::notice::Skipping musichoarder/api version 303: shares tag pr-7 with other tags (pr-7,latest)" "$out2"; then
  passed=$((passed + 1))
fi

# Case 3: Non-array API error payload (e.g. JSON object) does not abort filtering or subsequent packages.
case3="$tmp_dir/case3"
reset_state "$case3"
echo '{"message": "Not Found", "status": "404"}' > "$case3/api-versions.json"
echo '[{"id": 401, "metadata": {"container": {"tags": ["pr-9"]}}}]' > "$case3/frontend-versions.json"

out3="$(run_step "$case3" "9")"
deletes3="$(cat "$case3/deletes.log")"
expected_deletes3="/users/testowner/packages/container/musichoarder%2Ffrontend/versions/401"
if assert_eq "case3-non-array-payload" "$expected_deletes3" "$deletes3" \
  && assert_not_contains "case3-no-jq-error" "Cannot index" "$out3"; then
  passed=$((passed + 1))
fi

# Case 4: Non-zero `gh api --paginate` exit logs a notice and continues to the next package.
case4="$tmp_dir/case4"
reset_state "$case4"
touch "$case4/fail-api-list"
echo '[{"id": 501, "metadata": {"container": {"tags": ["pr-12"]}}}]' > "$case4/frontend-versions.json"

out4="$(run_step "$case4" "12")"
deletes4="$(cat "$case4/deletes.log")"
expected_deletes4="/users/testowner/packages/container/musichoarder%2Ffrontend/versions/501"
if assert_eq "case4-list-failure-continues" "$expected_deletes4" "$deletes4" \
  && assert_contains "case4-list-failure-notice" "::notice::could not list musichoarder/api versions" "$out4"; then
  passed=$((passed + 1))
fi

# Case 5: Best-effort DELETE failure logs a notice and continues deleting remaining versions.
case5="$tmp_dir/case5"
reset_state "$case5"
cat <<'EOF' > "$case5/api-versions.json"
[
  {"id": 601, "metadata": {"container": {"tags": ["pr-15"]}}},
  {"id": 602, "metadata": {"container": {"tags": ["pr-15"]}}}
]
EOF
echo '[]' > "$case5/frontend-versions.json"
echo "601" > "$case5/fail-delete-id"

out5="$(run_step "$case5" "15")"
deletes5="$(cat "$case5/deletes.log")"
expected_deletes5=$'/users/testowner/packages/container/musichoarder%2Fapi/versions/601\n/users/testowner/packages/container/musichoarder%2Fapi/versions/602'
if assert_eq "case5-delete-failure-continues" "$expected_deletes5" "$deletes5" \
  && assert_contains "case5-delete-failure-notice" "::notice::could not delete musichoarder/api version 601" "$out5"; then
  passed=$((passed + 1))
fi

echo "PR preview GHCR prune tests: ${passed} passed, ${failed} failed"
if [[ "$failed" -ne 0 ]]; then
  exit 1
fi
