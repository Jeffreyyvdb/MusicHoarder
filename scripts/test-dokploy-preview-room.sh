#!/usr/bin/env bash
# Regression tests for `dokploy-preview.sh room`, with a stub curl that answers project.all.
set -euo pipefail

SCRIPT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/dokploy-preview.sh"
tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

cat > "$tmp_dir/curl" <<'STUB'
#!/usr/bin/env bash
while [ "$#" -gt 0 ]; do
  if [ "$1" = -o ]; then out="$2"; fi
  shift
done
cat "$STUB_BODY" > "$out"
printf '%s' "$STUB_STATUS"
STUB
chmod +x "$tmp_dir/curl"

failed=0
# check <name> <expected output, or "fails"> <http status> <compose name...>
check() {
  local name="$1" expected="$2" status="$3" output
  shift 3
  printf '%s\n' "$@" | jq -R . | jq -s '[{environments: [{environmentId: "previews",
    compose: map({name: ., composeId: ("id-" + .)})}]}]' > "$tmp_dir/body.json"
  output="$(PATH="$tmp_dir:$PATH" STUB_BODY="$tmp_dir/body.json" STUB_STATUS="$status" GITHUB_OUTPUT='' \
    DOKPLOY_URL=https://dokploy.example DOKPLOY_API_KEY=key DOKPLOY_PREVIEW_ENVIRONMENT_ID=previews \
    PREVIEW_MAX_STACKS=2 PR=7 bash "$SCRIPT" room 2> /dev/null)" || output=fails
  if [[ "$output" != "$expected" ]]; then
    echo "FAIL [$name]: expected '$expected', got '$output'" >&2
    failed=1
  fi
}

check "a free slot" room=true 200 pr-1
check "other apps do not count" room=true 200 pr-1 database
check "every slot taken" room=false 200 pr-1 pr-2
check "this PR has a slot already" room=true 200 pr-1 pr-7
check "Dokploy fails" fails 500 pr-1

[ "$failed" -eq 0 ] && echo "dokploy-preview room: all cases passed."
