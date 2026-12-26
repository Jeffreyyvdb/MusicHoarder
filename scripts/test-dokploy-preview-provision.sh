#!/usr/bin/env bash
# Regression tests for `dokploy-preview.sh provision` and `.github/workflows/pr-preview.yml`:
#   - Shared `deploy` concurrency group with `cancel-in-progress: false` while preserving per-PR
#     workflow-level concurrency.
#   - Aligned `deploy` job `timeout-minutes` exceeding wait_for_deploy + rollback budgets.
#   - Readiness timeout diagnostics (HTTP status, curl stderr, Dokploy composeStatus).
#   - Rollback of newly created stacks on compose.update, compose.deploy, and wait_for_deploy
#     failures without calling check_closed / gh, and without touching non-preview or other-PR
#     Docker resources.
#   - Preservation of pre-existing stacks on redeploy failures.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SCRIPT="$ROOT/scripts/dokploy-preview.sh"
WORKFLOW="$ROOT/.github/workflows/pr-preview.yml"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

mock_bin="$tmp_dir/bin"
mkdir -p "$mock_bin"

# Stub gh so any accidental check_closed call during rollback fails loudly and is logged.
cat > "$mock_bin/gh" <<'STUB'
#!/usr/bin/env bash
printf 'gh %s\n' "$*" >> "${STUB_LOG:?}"
exit 1
STUB
chmod +x "$mock_bin/gh"

# Stub curl supporting both Dokploy API calls and /login readiness probes.
cat > "$mock_bin/curl" <<'STUB'
#!/usr/bin/env bash
set -euo pipefail
out=""
data=""
write_fmt=""
url=""
while [[ "$#" -gt 0 ]]; do
  case "$1" in
    -o) out="$2"; shift 2 ;;
    --data) data="$2"; shift 2 ;;
    -w) write_fmt="$2"; shift 2 ;;
    -H|-X|--max-time) shift 2 ;;
    *) url="$1"; shift ;;
  esac
done

state_dir="${STUB_STATE:?}"
log_file="${STUB_LOG:?}"

if [[ "$url" == */login ]]; then
  printf 'LOGIN %s\n' "$url" >> "$log_file"
  if [[ -n "${STUB_LOGIN_ERR:-}" ]]; then
    printf '%s\n' "$STUB_LOGIN_ERR" >&2
  fi
  if [[ -n "$write_fmt" ]]; then
    printf '%s' "${STUB_LOGIN_STATUS:-502}"
  fi
  exit "${STUB_LOGIN_RC:-22}"
fi

proc="${url#*/api/}"
proc_base="${proc%%\?*}"
compact_data=""
if [[ -n "$data" ]]; then
  compact_data="$(jq -c . <<<"$data" 2>/dev/null || printf '%s' "$data" | tr '\n' ' ')"
fi
printf '%s %s\n' "$proc_base" "$compact_data" >> "$log_file"

write_resp() {
  local status="$1" body="$2"
  if [[ -n "$out" ]]; then
    printf '%s' "$body" > "$out"
  else
    printf '%s' "$body"
  fi
  if [[ -n "$write_fmt" ]]; then
    printf '%s' "$status"
  fi
  if [[ ! "$status" =~ ^2 ]]; then
    exit 22
  fi
  exit 0
}

case "$proc_base" in
  project.all)
    if [[ -f "$state_dir/delete_polls_left" ]]; then
      left="$(cat "$state_dir/delete_polls_left")"
      if (( left <= 1 )); then
        rm -f "$state_dir/delete_polls_left"
        printf '[{"environments":[{"environmentId":"previews","compose":[]}]}]\n' > "$state_dir/projects.json"
      else
        printf '%s\n' "$((left - 1))" > "$state_dir/delete_polls_left"
      fi
    fi
    write_resp 200 "$(cat "$state_dir/projects.json")"
    ;;
  compose.create)
    cstatus="${STUB_COMPOSE_STATUS:-error}"
    jq --arg st "$cstatus" '
      .[0].environments[0].compose += [{name: "pr-42", composeId: "cid-new", composeStatus: $st}]
    ' "$state_dir/projects.json" > "$state_dir/projects.json.tmp"
    mv "$state_dir/projects.json.tmp" "$state_dir/projects.json"
    write_resp 200 '{"composeId":"cid-new"}'
    ;;
  compose.update)
    write_resp "${STUB_UPDATE_STATUS:-200}" '{}'
    ;;
  domain.create)
    write_resp 200 '{}'
    ;;
  deployment.allByCompose)
    if [[ -f "$state_dir/deployed" ]]; then
      write_resp 200 '[{"deploymentId":"dep-1","status":"done","createdAt":"2026-12-26T00:00:00Z"}]'
    else
      write_resp 200 '[]'
    fi
    ;;
  compose.deploy)
    status="${STUB_DEPLOY_STATUS:-200}"
    if [[ "$status" =~ ^2 ]]; then
      touch "$state_dir/deployed"
    fi
    write_resp "$status" '{}'
    ;;
  compose.cleanQueues)
    write_resp 200 '{}'
    ;;
  compose.delete)
    polls="${STUB_DELETE_POLL_COUNT:-0}"
    if (( polls > 0 )); then
      printf '%s\n' "$polls" > "$state_dir/delete_polls_left"
    else
      printf '[{"environments":[{"environmentId":"previews","compose":[]}]}]\n' > "$state_dir/projects.json"
    fi
    write_resp "${STUB_DELETE_STATUS:-200}" '{}'
    ;;
  docker.getContainers)
    write_resp 200 '[
      {"name":"prod-api-1","containerId":"c-prod"},
      {"name":"mh-pr-420-abcd-api-1","containerId":"c-420"},
      {"name":"mh-pr-42-abcd-api-1","containerId":"c-42"}
    ]'
    ;;
  dockerVolume.getVolumes)
    write_resp 200 '[
      {"Name":"prod_pgdata"},
      {"Name":"mh-pr-420-abcd_pgdata"},
      {"Name":"mh-pr-42-abcd_pgdata"}
    ]'
    ;;
  network.networksToSync)
    write_resp 200 '{"importable":[{"name":"mh-pr-42-abcd"},{"name":"mh-pr-420-abcd"}]}'
    ;;
  network.all)
    if [[ -f "$state_dir/net_imported" ]]; then
      write_resp 200 '[{"name":"mh-pr-42-abcd","networkId":"net-42"}]'
    else
      write_resp 200 '[]'
    fi
    ;;
  network.import)
    if grep -Fq 'mh-pr-42-abcd' <<<"$data"; then
      touch "$state_dir/net_imported"
    fi
    write_resp 200 '{}'
    ;;
  docker.removeContainer|dockerVolume.removeVolume|network.remove)
    write_resp 200 '{}'
    ;;
  *)
    printf 'unexpected Dokploy endpoint: %s\n' "$proc" >&2
    write_resp 500 '{}'
    ;;
esac
STUB
chmod +x "$mock_bin/curl"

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

# 1. Workflow concurrency and timeout budget alignment
check_workflow_config() {
  local name="workflow-concurrency-and-timeout-budget"
  local top_group top_cancel deploy_group deploy_cancel deploy_timeout
  local deploy_wait ready_wait delete_polls delete_interval net_polls rollback_budget total_budget

  top_group="$(awk '
    /^concurrency:/ { in_c=1; next }
    in_c && /^[^[:space:]]/ { in_c=0 }
    in_c && /^  group:/ { sub(/^  group:[[:space:]]*/, ""); print; exit }
  ' "$WORKFLOW")"
  top_cancel="$(awk '
    /^concurrency:/ { in_c=1; next }
    in_c && /^[^[:space:]]/ { in_c=0 }
    in_c && /^  cancel-in-progress:/ { sub(/^  cancel-in-progress:[[:space:]]*/, ""); print; exit }
  ' "$WORKFLOW")"

  deploy_group="$(awk '
    /^  deploy:/ { in_d=1; next }
    in_d && /^  [A-Za-z0-9_-]+:/ { in_d=0 }
    in_d && /^    concurrency:/ { in_c=1; next }
    in_c && /^    [A-Za-z0-9_-]+:/ { in_c=0 }
    in_c && /^      group:/ { sub(/^      group:[[:space:]]*/, ""); print; exit }
  ' "$WORKFLOW")"
  deploy_cancel="$(awk '
    /^  deploy:/ { in_d=1; next }
    in_d && /^  [A-Za-z0-9_-]+:/ { in_d=0 }
    in_d && /^    concurrency:/ { in_c=1; next }
    in_c && /^    [A-Za-z0-9_-]+:/ { in_c=0 }
    in_c && /^      cancel-in-progress:/ { sub(/^      cancel-in-progress:[[:space:]]*/, ""); print; exit }
  ' "$WORKFLOW")"
  deploy_timeout="$(awk '
    /^  deploy:/ { in_d=1; next }
    in_d && /^  [A-Za-z0-9_-]+:/ { in_d=0 }
    in_d && /^    timeout-minutes:/ { sub(/^    timeout-minutes:[[:space:]]*/, ""); sub(/[[:space:]]*#.*$/, ""); print; exit }
  ' "$WORKFLOW")"

  if [[ "$top_group" != *"pull_request.number"* || "$top_cancel" != "true" ]]; then
    fail_case "$name" "top-level per-PR concurrency changed: group='$top_group' cancel='$top_cancel'"
    return
  fi
  if [[ -z "$deploy_group" || "$deploy_group" == *"pull_request.number"* || "$deploy_cancel" != "false" ]]; then
    fail_case "$name" "deploy job must have shared concurrency with cancel-in-progress: false (got group='$deploy_group' cancel='$deploy_cancel')"
    return
  fi
  if [[ ! "$deploy_timeout" =~ ^[1-9][0-9]*$ ]] || (( deploy_timeout > 60 )); then
    fail_case "$name" "deploy timeout-minutes must be 1..60, got '$deploy_timeout'"
    return
  fi

  deploy_wait="$(sed -n 's/.*PREVIEW_DEPLOY_TIMEOUT_SECONDS:-\([0-9][0-9]*\).*/\1/p' "$SCRIPT" | head -n 1)"
  ready_wait="$(sed -n 's/.*PREVIEW_READY_TIMEOUT_SECONDS:-\([0-9][0-9]*\).*/\1/p' "$SCRIPT" | head -n 1)"
  delete_polls="$(sed -n 's/.*PREVIEW_DELETE_CONFIRM_ATTEMPTS:-\([0-9][0-9]*\).*/\1/p' "$SCRIPT" | head -n 1)"
  delete_interval="$(sed -n 's/.*PREVIEW_CLEANUP_POLL_INTERVAL_SECONDS:-\([0-9][0-9]*\).*/\1/p' "$SCRIPT" | head -n 1)"
  net_polls="$(sed -n 's/.*PREVIEW_NETWORK_REMOVE_ATTEMPTS:-\([0-9][0-9]*\).*/\1/p' "$SCRIPT" | head -n 1)"

  if [[ -z "$deploy_wait" || -z "$ready_wait" || -z "$delete_polls" || -z "$delete_interval" || -z "$net_polls" ]]; then
    fail_case "$name" "failed to parse default wait budgets from dokploy-preview.sh"
    return
  fi

  rollback_budget=$(( (delete_polls + net_polls) * delete_interval ))
  total_budget=$(( deploy_wait + ready_wait + rollback_budget ))
  if (( deploy_timeout * 60 <= total_budget )); then
    fail_case "$name" "deploy timeout (${deploy_timeout}m = $((deploy_timeout * 60))s) must exceed wait+rollback budget (${total_budget}s)"
    return
  fi

  pass_case "$name"
}

run_provision() {
  local case_dir="$1" existing_json="$2"
  shift 2
  mkdir -p "$case_dir/state"
  printf '%s\n' "$existing_json" > "$case_dir/state/projects.json"
  : > "$case_dir/api.log"
  : > "$case_dir/stderr.log"

  local rc=0
  env \
    PATH="$mock_bin:$PATH" \
    STUB_STATE="$case_dir/state" \
    STUB_LOG="$case_dir/api.log" \
    DOKPLOY_URL="https://dokploy.example" \
    DOKPLOY_API_KEY="test-key" \
    DOKPLOY_PREVIEW_ENVIRONMENT_ID="previews" \
    PREVIEW_BASE_DOMAIN="preview.example" \
    PREVIEW_POSTGRES_PASSWORD="pw" \
    PREVIEW_OWNER_EMAIL="owner@example.com" \
    API_IMAGE="ghcr.io/example/api:pr-42" \
    FRONTEND_IMAGE="ghcr.io/example/frontend:pr-42" \
    PR="42" \
    PREVIEW_DEPLOY_TIMEOUT_SECONDS="0" \
    PREVIEW_READY_TIMEOUT_SECONDS="0" \
    PREVIEW_POLL_INTERVAL_SECONDS="0" \
    PREVIEW_CLEANUP_POLL_INTERVAL_SECONDS="0" \
    GITHUB_OUTPUT="$case_dir/github_output" \
    "$@" \
    bash "$SCRIPT" provision >"$case_dir/stdout.log" 2>"$case_dir/stderr.log" || rc=$?
  printf '%s' "$rc"
}

EMPTY_PROJECTS='[{"environments":[{"environmentId":"previews","compose":[]}]}]'
EXISTING_PROJECTS='[{"environments":[{"environmentId":"previews","compose":[{"name":"pr-42","composeId":"cid-existing","composeStatus":"done"}]}]}]'

check_workflow_config

# 2. New stack readiness timeout (HTTP 502) logs diagnostics and rolls back only PR 42 resources
case_dir="$tmp_dir/new-ready-502"
rc="$(run_provision "$case_dir" "$EMPTY_PROJECTS" \
  STUB_COMPOSE_STATUS="error" \
  STUB_LOGIN_STATUS="502" \
  STUB_LOGIN_RC="22" \
  STUB_LOGIN_ERR="curl: (22) The requested URL returned error: 502")"
if [[ "$rc" -eq 0 ]]; then
  fail_case "new-stack-readiness-502" "expected non-zero exit"
elif ! grep -Fq "::error::" "$case_dir/stderr.log" \
  || ! grep -Fq "502" "$case_dir/stderr.log" \
  || ! grep -Fq "The requested URL returned error: 502" "$case_dir/stderr.log" \
  || ! grep -Fq "composeStatus: error" "$case_dir/stderr.log"; then
  fail_case "new-stack-readiness-502" "missing diagnostics in stderr: $(cat "$case_dir/stderr.log")"
elif ! grep -Fq 'compose.cleanQueues {"composeId":"cid-new"}' "$case_dir/api.log" \
  || ! grep -Fq 'compose.delete {"composeId":"cid-new","deleteVolumes":true}' "$case_dir/api.log" \
  || ! grep -Fq 'docker.removeContainer {"containerId":"c-42"}' "$case_dir/api.log" \
  || ! grep -Fq 'dockerVolume.removeVolume {"volumeName":"mh-pr-42-abcd_pgdata"}' "$case_dir/api.log" \
  || ! grep -Fq 'network.remove {"networkId":"net-42"}' "$case_dir/api.log"; then
  fail_case "new-stack-readiness-502" "missing rollback calls in log: $(cat "$case_dir/api.log")"
elif grep -Eq 'c-prod|c-420|prod_pgdata|mh-pr-420|gh ' "$case_dir/api.log"; then
  fail_case "new-stack-readiness-502" "rollback touched non-PR-42 resource or called gh: $(cat "$case_dir/api.log")"
else
  pass_case "new-stack-readiness-502"
fi

# 3. New stack readiness timeout (transport error 000) + compose.delete 520 polling
case_dir="$tmp_dir/new-ready-000-delete-520"
rc="$(run_provision "$case_dir" "$EMPTY_PROJECTS" \
  STUB_COMPOSE_STATUS="running" \
  STUB_LOGIN_STATUS="000" \
  STUB_LOGIN_RC="7" \
  STUB_LOGIN_ERR="curl: (7) Failed to connect to pr-42-preview.example port 443" \
  STUB_DELETE_STATUS="520" \
  STUB_DELETE_POLL_COUNT="2")"
if [[ "$rc" -eq 0 ]]; then
  fail_case "new-stack-readiness-000-and-delete-520" "expected non-zero exit"
elif ! grep -Fq "HTTP status: 000" "$case_dir/stderr.log" \
  || ! grep -Fq "Failed to connect to pr-42-preview.example port 443" "$case_dir/stderr.log" \
  || ! grep -Fq "composeStatus: running" "$case_dir/stderr.log"; then
  fail_case "new-stack-readiness-000-and-delete-520" "missing transport diagnostics: $(cat "$case_dir/stderr.log")"
elif ! grep -Fq 'docker.removeContainer {"containerId":"c-42"}' "$case_dir/api.log" \
  || ! grep -Fq 'network.remove {"networkId":"net-42"}' "$case_dir/api.log"; then
  fail_case "new-stack-readiness-000-and-delete-520" "did not purge leftovers after 520 compose.delete poll: $(cat "$case_dir/api.log")"
else
  pass_case "new-stack-readiness-000-and-delete-520"
fi

# 4. New stack compose.update failure rolls back
case_dir="$tmp_dir/new-update-fail"
rc="$(run_provision "$case_dir" "$EMPTY_PROJECTS" STUB_UPDATE_STATUS="500")"
if [[ "$rc" -eq 0 ]]; then
  fail_case "new-stack-update-failure-rollback" "expected non-zero exit"
elif ! grep -Fq 'compose.cleanQueues {"composeId":"cid-new"}' "$case_dir/api.log" \
  || ! grep -Fq 'compose.delete {"composeId":"cid-new","deleteVolumes":true}' "$case_dir/api.log" \
  || ! grep -Fq 'docker.removeContainer {"containerId":"c-42"}' "$case_dir/api.log"; then
  fail_case "new-stack-update-failure-rollback" "expected rollback after compose.update failure: $(cat "$case_dir/api.log")"
elif grep -Fq 'gh ' "$case_dir/api.log"; then
  fail_case "new-stack-update-failure-rollback" "rollback unexpectedly called gh"
else
  pass_case "new-stack-update-failure-rollback"
fi

# 5. New stack compose.deploy failure rolls back
case_dir="$tmp_dir/new-deploy-fail"
rc="$(run_provision "$case_dir" "$EMPTY_PROJECTS" STUB_DEPLOY_STATUS="500")"
if [[ "$rc" -eq 0 ]]; then
  fail_case "new-stack-deploy-failure-rollback" "expected non-zero exit"
elif ! grep -Fq 'compose.cleanQueues {"composeId":"cid-new"}' "$case_dir/api.log" \
  || ! grep -Fq 'compose.delete {"composeId":"cid-new","deleteVolumes":true}' "$case_dir/api.log" \
  || ! grep -Fq 'network.remove {"networkId":"net-42"}' "$case_dir/api.log"; then
  fail_case "new-stack-deploy-failure-rollback" "expected rollback after compose.deploy failure: $(cat "$case_dir/api.log")"
else
  pass_case "new-stack-deploy-failure-rollback"
fi

# 6. Existing stack readiness timeout emits diagnostics and keeps stack intact
case_dir="$tmp_dir/existing-ready-fail"
rc="$(run_provision "$case_dir" "$EXISTING_PROJECTS" \
  STUB_LOGIN_STATUS="503" \
  STUB_LOGIN_RC="22" \
  STUB_LOGIN_ERR="curl: (22) The requested URL returned error: 503")"
if [[ "$rc" -eq 0 ]]; then
  fail_case "existing-stack-readiness-preserves-stack" "expected non-zero exit"
elif ! grep -Fq "503" "$case_dir/stderr.log" \
  || ! grep -Fq "The requested URL returned error: 503" "$case_dir/stderr.log" \
  || ! grep -Fq "composeStatus: done" "$case_dir/stderr.log"; then
  fail_case "existing-stack-readiness-preserves-stack" "missing diagnostics: $(cat "$case_dir/stderr.log")"
elif grep -Eq 'compose\.create|compose\.cleanQueues|compose\.delete|removeContainer|removeVolume|network\.remove' "$case_dir/api.log"; then
  fail_case "existing-stack-readiness-preserves-stack" "existing stack was unexpectedly rolled back: $(cat "$case_dir/api.log")"
else
  pass_case "existing-stack-readiness-preserves-stack"
fi

# 7. Existing stack compose.update and compose.deploy failures keep stack intact
case_dir="$tmp_dir/existing-update-fail"
rc="$(run_provision "$case_dir" "$EXISTING_PROJECTS" STUB_UPDATE_STATUS="500")"
if [[ "$rc" -eq 0 ]] || grep -Eq 'compose\.cleanQueues|compose\.delete' "$case_dir/api.log"; then
  fail_case "existing-stack-update-preserves-stack" "rc=$rc log=$(cat "$case_dir/api.log")"
else
  pass_case "existing-stack-update-preserves-stack"
fi

case_dir="$tmp_dir/existing-deploy-fail"
rc="$(run_provision "$case_dir" "$EXISTING_PROJECTS" STUB_DEPLOY_STATUS="500")"
if [[ "$rc" -eq 0 ]] || grep -Eq 'compose\.cleanQueues|compose\.delete' "$case_dir/api.log"; then
  fail_case "existing-stack-deploy-preserves-stack" "rc=$rc log=$(cat "$case_dir/api.log")"
else
  pass_case "existing-stack-deploy-preserves-stack"
fi

echo ""
echo "Results: $passed passed, $failed failed"
[[ "$failed" -eq 0 ]]
