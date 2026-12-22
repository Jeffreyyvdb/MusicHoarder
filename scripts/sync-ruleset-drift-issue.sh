#!/usr/bin/env bash
# Manages a single idempotent GitHub tracking issue (labeled `ruleset-drift`) for main branch
# ruleset drift detected by `.github/workflows/ruleset-drift.yml`.
#
# Behavior:
#   - On drift (`--status 1`): ensures the tracking label exists, then opens one issue if none is
#     open or updates the existing issue body and posts a comment only when the diff hash changes.
#   - On clean check (`--status 0`): posts a resolution comment noting live ruleset 16612368
#     matches `.github/rulesets/main.json` and closes any open `ruleset-drift` issues.
#
# Usage:
#   bash scripts/sync-ruleset-drift-issue.sh --status 1 --diff-file /tmp/drift.diff [--run-url <url>]
#   bash scripts/sync-ruleset-drift-issue.sh --status 0 [--run-url <url>]
set -euo pipefail

REPO="${REPO:-Jeffreyyvdb/MusicHoarder}"
RULESET_ID="${RULESET_ID:-16612368}"
RULESET_FILE="${RULESET_FILE:-.github/rulesets/main.json}"
DRIFT_LABEL="${DRIFT_LABEL:-ruleset-drift}"
DRIFT_LABEL_COLOR="${DRIFT_LABEL_COLOR:-d93f0b}"
DRIFT_LABEL_DESCRIPTION="${DRIFT_LABEL_DESCRIPTION:-Live GitHub ruleset has drifted from versioned config}"
MAX_DIFF_CHARS="${MAX_DIFF_CHARS:-55000}"

usage() {
  cat <<'EOF'
Usage: bash scripts/sync-ruleset-drift-issue.sh --status <0|1> [--diff-file <path>] [--run-url <url>]

Options:
  --status <0|1>     0 = ruleset matches desired config; 1 = drift detected.
  --diff-file <path> Path to unified diff file (required when --status 1).
  --run-url <url>    Optional GitHub Actions workflow run URL to link in the issue/comment.
  -h, --help         Show this help message.
EOF
}

status=""
diff_file=""
run_url=""

while [ "$#" -gt 0 ]; do
  case "$1" in
    --status)
      if [ "$#" -lt 2 ]; then
        echo "error: --status requires an argument" >&2
        exit 2
      fi
      status="$2"
      shift 2
      ;;
    --diff-file)
      if [ "$#" -lt 2 ]; then
        echo "error: --diff-file requires an argument" >&2
        exit 2
      fi
      diff_file="$2"
      shift 2
      ;;
    --run-url)
      if [ "$#" -lt 2 ]; then
        echo "error: --run-url requires an argument" >&2
        exit 2
      fi
      run_url="$2"
      shift 2
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "error: unknown argument '$1'" >&2
      usage >&2
      exit 2
      ;;
  esac
done

if [ "$status" != "0" ] && [ "$status" != "1" ]; then
  echo "error: --status must be 0 or 1" >&2
  usage >&2
  exit 2
fi

if ! command -v gh >/dev/null 2>&1; then
  echo "error: gh (GitHub CLI) is required on PATH" >&2
  exit 2
fi

if ! command -v jq >/dev/null 2>&1; then
  echo "error: jq is required on PATH" >&2
  exit 2
fi

gh_api() {
  gh api \
    -H "Accept: application/vnd.github+json" \
    -H "X-GitHub-Api-Version: 2022-11-28" \
    "$@"
}

compute_sha256() {
  local file="$1"
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$file" | awk '{print $1}'
  elif command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "$file" | awk '{print $1}'
  else
    echo "error: sha256sum or shasum is required on PATH" >&2
    exit 2
  fi
}

ensure_label() {
  local encoded_label=""
  local payload=""
  encoded_label="$(jq -rn --arg v "$DRIFT_LABEL" '$v | @uri')"
  if gh_api "repos/${REPO}/labels/${encoded_label}" >/dev/null 2>&1; then
    return 0
  fi

  payload="$(jq -n \
    --arg name "$DRIFT_LABEL" \
    --arg color "$DRIFT_LABEL_COLOR" \
    --arg description "$DRIFT_LABEL_DESCRIPTION" \
    '{name: $name, color: $color, description: $description}')"

  # Ignore 422 race if another run created the label concurrently.
  gh_api --method POST "repos/${REPO}/labels" --input - <<< "$payload" >/dev/null 2>&1 || true
}

list_open_drift_issues() {
  local encoded_label=""
  encoded_label="$(jq -rn --arg v "$DRIFT_LABEL" '$v | @uri')"
  gh_api "repos/${REPO}/issues?state=open&labels=${encoded_label}&per_page=100" \
    | jq -c '[.[] | select(.pull_request == null)] | sort_by(.number)'
}

extract_diff_hash() {
  local body="$1"
  local pattern='<!-- ruleset-drift-sha256:([0-9a-f]{64}) -->'
  if [[ "$body" =~ $pattern ]]; then
    printf '%s' "${BASH_REMATCH[1]}"
  fi
}

format_diff_for_markdown() {
  local raw_diff="$1"
  if [ "${#raw_diff}" -gt "$MAX_DIFF_CHARS" ]; then
    printf '%s\n... (diff truncated to %s characters; see workflow run logs for full output)' \
      "${raw_diff:0:$MAX_DIFF_CHARS}" "$MAX_DIFF_CHARS"
  else
    printf '%s' "$raw_diff"
  fi
}

build_issue_body() {
  local diff_text="$1"
  local diff_hash="$2"
  local run_line=""

  if [ -n "$run_url" ]; then
    run_line="- **Workflow run**: ${run_url}"
  else
    run_line="- **Workflow**: \`.github/workflows/ruleset-drift.yml\`"
  fi

  cat <<EOF
Live GitHub ruleset \`${RULESET_ID}\` protecting \`main\` has drifted from \`${RULESET_FILE}\`.

### Reconciliation

Run the following from an authorized maintainer CLI session (repository admin credentials are intentionally not stored in GitHub Actions):

\`\`\`bash
bash scripts/sync-main-ruleset.sh --verify-checks --apply
\`\`\`

Or apply directly without preflight check verification:

\`\`\`bash
bash scripts/sync-main-ruleset.sh --apply
\`\`\`

### Details

${run_line}
- **Ruleset ID**: \`${RULESET_ID}\`
- **Versioned config**: \`${RULESET_FILE}\`

### Unified diff

\`\`\`diff
${diff_text}
\`\`\`

<!-- ruleset-drift-sha256:${diff_hash} -->
EOF
}

build_update_comment() {
  local diff_text="$1"
  local run_ref=""

  if [ -n "$run_url" ]; then
    run_ref=" in [workflow run](${run_url})"
  fi

  cat <<EOF
Ruleset drift diff for live ruleset \`${RULESET_ID}\` changed${run_ref}. Updated the issue description with the latest diff.

Reconcile from an authorized maintainer session with:

\`\`\`bash
bash scripts/sync-main-ruleset.sh --apply
\`\`\`

\`\`\`diff
${diff_text}
\`\`\`
EOF
}

build_resolution_comment() {
  local run_ref=""
  if [ -n "$run_url" ]; then
    run_ref=" ([workflow run](${run_url}))"
  fi
  printf "Resolved: live GitHub ruleset \`%s\` now matches \`%s\`%s. Closing this tracking issue.\n" \
    "$RULESET_ID" "$RULESET_FILE" "$run_ref"
}

open_issues="$(list_open_drift_issues)"

if [ "$status" -eq 0 ]; then
  issue_count="$(jq 'length' <<< "$open_issues")"
  if [ "$issue_count" -eq 0 ]; then
    echo "no open '${DRIFT_LABEL}' tracking issues to close"
    exit 0
  fi

  comment_body="$(build_resolution_comment)"
  comment_payload="$(jq -n --arg body "$comment_body" '{body: $body}')"
  close_payload='{"state":"closed","state_reason":"completed"}'

  while IFS= read -r issue_number; do
    if [ -n "$issue_number" ]; then
      gh_api --method POST "repos/${REPO}/issues/${issue_number}/comments" --input - <<< "$comment_payload" >/dev/null
      gh_api --method PATCH "repos/${REPO}/issues/${issue_number}" --input - <<< "$close_payload" >/dev/null
      echo "closed resolved '${DRIFT_LABEL}' tracking issue #${issue_number}"
    fi
  done < <(jq -r '.[].number' <<< "$open_issues")
  exit 0
fi

# status == 1 (drift detected)
if [ -z "$diff_file" ] || [ ! -s "$diff_file" ]; then
  echo "error: --diff-file must point to a non-empty diff file when --status 1" >&2
  exit 2
fi

diff_hash="$(compute_sha256 "$diff_file")"
raw_diff="$(<"$diff_file")"
formatted_diff="$(format_diff_for_markdown "$raw_diff")"
issue_title="Ruleset drift detected on main (ruleset ${RULESET_ID})"
issue_body="$(build_issue_body "$formatted_diff" "$diff_hash")"

issue_count="$(jq 'length' <<< "$open_issues")"
if [ "$issue_count" -eq 0 ]; then
  ensure_label
  create_payload="$(jq -n \
    --arg title "$issue_title" \
    --arg body "$issue_body" \
    --arg label "$DRIFT_LABEL" \
    '{title: $title, body: $body, labels: [$label]}')"
  created_number="$(gh_api --method POST "repos/${REPO}/issues" --input - <<< "$create_payload" | jq -r '.number')"
  echo "opened '${DRIFT_LABEL}' tracking issue #${created_number}"
  exit 0
fi

existing_number="$(jq -r '.[0].number' <<< "$open_issues")"
existing_body="$(jq -r '.[0].body // ""' <<< "$open_issues")"
existing_hash="$(extract_diff_hash "$existing_body")"

if [ "$existing_hash" = "$diff_hash" ]; then
  echo "existing '${DRIFT_LABEL}' tracking issue #${existing_number} already reflects current diff (${diff_hash:0:12}); no update needed"
  exit 0
fi

patch_payload="$(jq -n --arg title "$issue_title" --arg body "$issue_body" '{title: $title, body: $body}')"
gh_api --method PATCH "repos/${REPO}/issues/${existing_number}" --input - <<< "$patch_payload" >/dev/null

update_comment="$(build_update_comment "$formatted_diff")"
comment_payload="$(jq -n --arg body "$update_comment" '{body: $body}')"
gh_api --method POST "repos/${REPO}/issues/${existing_number}/comments" --input - <<< "$comment_payload" >/dev/null

echo "updated '${DRIFT_LABEL}' tracking issue #${existing_number} with new diff (${diff_hash:0:12})"
