#!/usr/bin/env bash
# Manages a single idempotent GitHub tracking issue (labeled `dependabot-app-secrets`) for missing
# Dependabot GitHub App secrets (`AUTO_MERGE_APP_ID` and `AUTO_MERGE_APP_PRIVATE_KEY`) reported by
# `.github/workflows/dependabot-auto-merge.yml` and synced via `.github/workflows/dependabot-app-secrets.yml`.
#
# Behavior:
#   - Strictly validates the JSON status artifact (boolean flags `configured`, `has_app_id`,
#     `has_private_key`, policy `category`, and positive integer `pr_number`).
#   - When `configured` is `false`: ensures the tracking label exists, then opens one issue if none
#     is open or updates the existing issue body and posts a comment only when the missing-secrets
#     state hash changes.
#   - When `configured` is `true`: posts a resolution comment linking the workflow run and closes
#     any open `dependabot-app-secrets` issues with `state_reason: "completed"`.
#
# Usage:
#   bash scripts/sync-dependabot-app-secrets-issue.sh --status-file /tmp/status.json [--run-url <url>]
set -euo pipefail

REPO="${REPO:-Jeffreyyvdb/MusicHoarder}"
TRACKING_LABEL="${TRACKING_LABEL:-dependabot-app-secrets}"
TRACKING_LABEL_COLOR="${TRACKING_LABEL_COLOR:-d93f0b}"
TRACKING_LABEL_DESCRIPTION="${TRACKING_LABEL_DESCRIPTION:-Missing GitHub App secrets for Dependabot auto-merge}"

usage() {
  cat <<'EOF'
Usage: bash scripts/sync-dependabot-app-secrets-issue.sh --status-file <path> [--run-url <url>]

Options:
  --status-file <path> Path to JSON readiness status artifact (required).
  --run-url <url>      Optional GitHub Actions workflow run URL to link in the issue/comment.
  -h, --help           Show this help message.
EOF
}

status_file=""
run_url=""

while [ "$#" -gt 0 ]; do
  case "$1" in
    --status-file)
      if [ "$#" -lt 2 ]; then
        echo "error: --status-file requires an argument" >&2
        exit 2
      fi
      status_file="$2"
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

if [ -z "$status_file" ] || [ ! -s "$status_file" ]; then
  echo "error: --status-file must point to a non-empty JSON file" >&2
  usage >&2
  exit 2
fi

if ! command -v jq >/dev/null 2>&1; then
  echo "error: jq is required on PATH" >&2
  exit 2
fi

if ! jq -e '
  type == "object"
  and (.configured | type) == "boolean"
  and (.has_app_id | type) == "boolean"
  and (.has_private_key | type) == "boolean"
  and (.configured == (.has_app_id and .has_private_key))
  and (.category == "eligible" or .category == "breaking")
  and ((.pr_number | type) == "number" and (.pr_number == (.pr_number | floor)) and .pr_number > 0)
' "$status_file" >/dev/null 2>&1; then
  echo "error: invalid readiness status JSON in '${status_file}'" >&2
  exit 2
fi

if ! command -v gh >/dev/null 2>&1; then
  echo "error: gh (GitHub CLI) is required on PATH" >&2
  exit 2
fi

configured="$(jq -r '.configured' "$status_file")"
has_app_id="$(jq -r '.has_app_id' "$status_file")"
has_private_key="$(jq -r '.has_private_key' "$status_file")"
category="$(jq -r '.category' "$status_file")"
pr_number="$(jq -r '.pr_number' "$status_file")"

gh_api() {
  gh api \
    -H "Accept: application/vnd.github+json" \
    -H "X-GitHub-Api-Version: 2022-11-28" \
    "$@"
}

compute_sha256_string() {
  local input="$1"
  if command -v sha256sum >/dev/null 2>&1; then
    printf '%s' "$input" | sha256sum | awk '{print $1}'
  elif command -v shasum >/dev/null 2>&1; then
    printf '%s' "$input" | shasum -a 256 | awk '{print $1}'
  else
    echo "error: sha256sum or shasum is required on PATH" >&2
    exit 2
  fi
}

ensure_label() {
  local encoded_label=""
  local payload=""
  encoded_label="$(jq -rn --arg v "$TRACKING_LABEL" '$v | @uri')"
  if gh_api "repos/${REPO}/labels/${encoded_label}" >/dev/null 2>&1; then
    return 0
  fi

  payload="$(jq -n \
    --arg name "$TRACKING_LABEL" \
    --arg color "$TRACKING_LABEL_COLOR" \
    --arg description "$TRACKING_LABEL_DESCRIPTION" \
    '{name: $name, color: $color, description: $description}')"

  # Ignore 422 race if another run created the label concurrently.
  gh_api --method POST "repos/${REPO}/labels" --input - <<< "$payload" >/dev/null 2>&1 || true
}

list_open_tracking_issues() {
  local encoded_label=""
  encoded_label="$(jq -rn --arg v "$TRACKING_LABEL" '$v | @uri')"
  gh_api "repos/${REPO}/issues?state=open&labels=${encoded_label}&per_page=100" \
    | jq -c '[.[] | select(.pull_request == null)] | sort_by(.number)'
}

extract_state_hash() {
  local body="$1"
  local pattern='<!-- dependabot-app-secrets-sha256:([0-9a-f]{64}) -->'
  if [[ "$body" =~ $pattern ]]; then
    printf '%s' "${BASH_REMATCH[1]}"
  fi
}

format_secret_status() {
  local present="$1"
  if [ "$present" = "true" ]; then
    printf 'configured'
  else
    printf 'missing'
  fi
}

build_issue_body() {
  local state_hash="$1"
  local app_id_status=""
  local private_key_status=""
  local run_line=""

  app_id_status="$(format_secret_status "$has_app_id")"
  private_key_status="$(format_secret_status "$has_private_key")"

  if [ -n "$run_url" ]; then
    run_line="- **Workflow run**: ${run_url}"
  else
    run_line="- **Workflow**: \`.github/workflows/dependabot-auto-merge.yml\`"
  fi

  cat <<EOF
\`Dependabot auto-merge\` is currently unable to auto-merge eligible Dependabot pull requests or post manual-review notices on breaking updates because one or more required Dependabot secrets are not configured.

Merging with \`GITHUB_TOKEN\` is intentionally disabled: GitHub enforces a read-only \`GITHUB_TOKEN\` on \`pull_request\` runs triggered by \`dependabot[bot]\`, and merging with \`GITHUB_TOKEN\` suppresses post-merge \`push\` workflows (\`CI\`, \`CodeQL\`, cache refreshes, and deploys) on \`main\`.

### Current secret status

- \`AUTO_MERGE_APP_ID\`: **${app_id_status}**
- \`AUTO_MERGE_APP_PRIVATE_KEY\`: **${private_key_status}**

### Setup steps

1. Create a GitHub App (under your account or organization **Settings > Developer settings > GitHub Apps > New GitHub App**).
2. Grant only these repository permissions (no Workflows, Administration, or organization-wide access):
   - **Contents: Read and write**
   - **Pull requests: Read and write**
3. Install the GitHub App as a **single-repository installation** on \`${REPO}\` only.
4. Generate a private key for the GitHub App and note the App's Client ID.
5. Add both secrets under **Settings > Secrets and variables > Dependabot** in \`${REPO}\`:
   - \`AUTO_MERGE_APP_ID\` — GitHub App Client ID
   - \`AUTO_MERGE_APP_PRIVATE_KEY\` — GitHub App private key PEM contents

### Details

${run_line}
- **Triggering PR**: #${pr_number} (\`${category}\`)
- **Auto-close**: This issue will close automatically on the first \`Dependabot auto-merge\` run after both Dependabot secrets are configured.

<!-- dependabot-app-secrets-sha256:${state_hash} -->
EOF
}

build_update_comment() {
  local app_id_status=""
  local private_key_status=""
  local run_ref=""

  app_id_status="$(format_secret_status "$has_app_id")"
  private_key_status="$(format_secret_status "$has_private_key")"

  if [ -n "$run_url" ]; then
    run_ref=" in [workflow run](${run_url})"
  fi

  cat <<EOF
Dependabot GitHub App secret configuration status changed${run_ref} (PR #${pr_number}, \`${category}\`). Updated the issue description with the latest status:

- \`AUTO_MERGE_APP_ID\`: **${app_id_status}**
- \`AUTO_MERGE_APP_PRIVATE_KEY\`: **${private_key_status}**

Configure both secrets under **Settings > Secrets and variables > Dependabot**.
EOF
}

build_resolution_comment() {
  local run_ref=""
  if [ -n "$run_url" ]; then
    run_ref=" ([workflow run](${run_url}))"
  fi
  printf "Resolved: both Dependabot secrets (\`AUTO_MERGE_APP_ID\` and \`AUTO_MERGE_APP_PRIVATE_KEY\`) are now configured%s. Closing this tracking issue.\n" \
    "$run_ref"
}

open_issues="$(list_open_tracking_issues)"

if [ "$configured" = "true" ]; then
  issue_count="$(jq 'length' <<< "$open_issues")"
  if [ "$issue_count" -eq 0 ]; then
    echo "no open '${TRACKING_LABEL}' tracking issues to close"
    exit 0
  fi

  comment_body="$(build_resolution_comment)"
  comment_payload="$(jq -n --arg body "$comment_body" '{body: $body}')"
  close_payload='{"state":"closed","state_reason":"completed"}'

  while IFS= read -r issue_number; do
    if [ -n "$issue_number" ]; then
      gh_api --method POST "repos/${REPO}/issues/${issue_number}/comments" --input - <<< "$comment_payload" >/dev/null
      gh_api --method PATCH "repos/${REPO}/issues/${issue_number}" --input - <<< "$close_payload" >/dev/null
      echo "closed resolved '${TRACKING_LABEL}' tracking issue #${issue_number}"
    fi
  done < <(jq -r '.[].number' <<< "$open_issues")
  exit 0
fi

# configured == false
state_input="$(printf 'has_app_id=%s\nhas_private_key=%s\n' "$has_app_id" "$has_private_key")"
state_hash="$(compute_sha256_string "$state_input")"
issue_title="Configure Dependabot GitHub App secrets for auto-merge"
issue_body="$(build_issue_body "$state_hash")"

issue_count="$(jq 'length' <<< "$open_issues")"
if [ "$issue_count" -eq 0 ]; then
  ensure_label
  create_payload="$(jq -n \
    --arg title "$issue_title" \
    --arg body "$issue_body" \
    --arg label "$TRACKING_LABEL" \
    '{title: $title, body: $body, labels: [$label]}')"
  created_number="$(gh_api --method POST "repos/${REPO}/issues" --input - <<< "$create_payload" | jq -r '.number')"
  echo "opened '${TRACKING_LABEL}' tracking issue #${created_number}"
  exit 0
fi

existing_number="$(jq -r '.[0].number' <<< "$open_issues")"
existing_body="$(jq -r '.[0].body // ""' <<< "$open_issues")"
existing_hash="$(extract_state_hash "$existing_body")"

if [ "$existing_hash" = "$state_hash" ]; then
  echo "existing '${TRACKING_LABEL}' tracking issue #${existing_number} already reflects current secret state (${state_hash:0:12}); no update needed"
  exit 0
fi

patch_payload="$(jq -n --arg title "$issue_title" --arg body "$issue_body" '{title: $title, body: $body}')"
gh_api --method PATCH "repos/${REPO}/issues/${existing_number}" --input - <<< "$patch_payload" >/dev/null

update_comment="$(build_update_comment)"
comment_payload="$(jq -n --arg body "$update_comment" '{body: $body}')"
gh_api --method POST "repos/${REPO}/issues/${existing_number}/comments" --input - <<< "$comment_payload" >/dev/null

echo "updated '${TRACKING_LABEL}' tracking issue #${existing_number} with new secret state (${state_hash:0:12})"
