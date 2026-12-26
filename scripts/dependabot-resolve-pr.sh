#!/usr/bin/env bash
#
# Resolves and validates a Dependabot pull request for `.github/workflows/dependabot-auto-merge.yml`
# across both `pull_request` and `workflow_dispatch` triggers.
#
# Fail-closed checks:
#   - `--pr-number` must be a strictly positive integer.
#   - PR author (`user.login`) must be `dependabot[bot]`.
#   - PR head repository (`head.repo.full_name`) must match `--repo`.
#   - PR base branch (`base.ref`) must be `main`.
#   - PR `state` must be `open`.
#   - When `--reject-draft` is passed (used on `workflow_dispatch`), draft PRs are rejected.
#
# Usage:
#   bash scripts/dependabot-resolve-pr.sh \
#     --repo <owner/repo> \
#     --pr-number <num> \
#     [--reject-draft] \
#     [--pr-file <json>] \
#     [--github-output <file>]
set -euo pipefail

REPO=""
PR_NUMBER=""
REJECT_DRAFT=0
PR_FILE=""
GITHUB_OUTPUT_FILE=""

trim() {
  local s="$1"
  s="${s#"${s%%[![:space:]]*}"}"
  s="${s%"${s##*[![:space:]]}"}"
  printf '%s' "$s"
}

while [ "$#" -gt 0 ]; do
  case "$1" in
    --repo)
      if [ "$#" -lt 2 ]; then
        echo "error: --repo requires a value" >&2
        exit 2
      fi
      REPO="$2"
      shift 2
      ;;
    --pr-number)
      if [ "$#" -lt 2 ]; then
        echo "error: --pr-number requires a value" >&2
        exit 2
      fi
      PR_NUMBER="$2"
      shift 2
      ;;
    --reject-draft)
      REJECT_DRAFT=1
      shift
      ;;
    --pr-file)
      if [ "$#" -lt 2 ]; then
        echo "error: --pr-file requires a file path" >&2
        exit 2
      fi
      PR_FILE="$2"
      shift 2
      ;;
    --github-output)
      if [ "$#" -lt 2 ]; then
        echo "error: --github-output requires a file path" >&2
        exit 2
      fi
      GITHUB_OUTPUT_FILE="$2"
      shift 2
      ;;
    *)
      echo "error: unknown argument '$1'" >&2
      exit 2
      ;;
  esac
done

if ! command -v jq >/dev/null 2>&1; then
  echo "::error::jq is required on PATH" >&2
  exit 1
fi

PR_NUMBER="$(trim "$PR_NUMBER")"
if [[ ! "$PR_NUMBER" =~ ^[1-9][0-9]*$ ]]; then
  echo "::error::Invalid pull request number '${PR_NUMBER}'; expected a positive integer." >&2
  exit 1
fi

if [ -z "$REPO" ]; then
  echo "::error::--repo is required." >&2
  exit 2
fi

pr_json=""
if [ -n "$PR_FILE" ]; then
  if [ ! -s "$PR_FILE" ]; then
    echo "::error::PR fixture file not found or empty: ${PR_FILE}" >&2
    exit 1
  fi
  pr_json="$(<"$PR_FILE")"
else
  if ! command -v gh >/dev/null 2>&1; then
    echo "::error::gh (GitHub CLI) is required on PATH" >&2
    exit 1
  fi
  if ! pr_json="$(
    gh api \
      -H "Accept: application/vnd.github+json" \
      -H "X-GitHub-Api-Version: 2022-11-28" \
      "repos/${REPO}/pulls/${PR_NUMBER}"
  )"; then
    echo "::error::Failed to fetch pull request #${PR_NUMBER} from ${REPO}." >&2
    exit 1
  fi
fi

if ! jq -e 'type == "object"' >/dev/null 2>&1 <<<"$pr_json"; then
  echo "::error::Pull request response for #${PR_NUMBER} is not a valid JSON object." >&2
  exit 1
fi

pr_state="$(jq -r '.state // ""' <<<"$pr_json")"
pr_draft="$(jq -r 'if .draft == true then "true" else "false" end' <<<"$pr_json")"
pr_base_ref="$(jq -r '.base.ref // ""' <<<"$pr_json")"
pr_head_ref="$(jq -r '.head.ref // ""' <<<"$pr_json")"
pr_head_sha="$(jq -r '.head.sha // ""' <<<"$pr_json")"
pr_author="$(jq -r '.user.login // ""' <<<"$pr_json")"
pr_head_repo="$(jq -r '.head.repo.full_name // ""' <<<"$pr_json")"
pr_title="$(jq -r '.title // ""' <<<"$pr_json")"
pr_body="$(jq -r '.body // ""' <<<"$pr_json")"
pr_html_url="$(jq -r '.html_url // ""' <<<"$pr_json")"

if [ "$pr_author" != "dependabot[bot]" ]; then
  echo "::error::Pull request #${PR_NUMBER} author is '${pr_author:-<empty>}', not 'dependabot[bot]'; refusing to run auto-merge." >&2
  exit 1
fi

if [ "$pr_head_repo" != "$REPO" ]; then
  echo "::error::Pull request #${PR_NUMBER} head repository '${pr_head_repo:-<empty>}' does not match '${REPO}'; refusing fork or external pull request." >&2
  exit 1
fi

if [ "$pr_base_ref" != "main" ]; then
  echo "::error::Pull request #${PR_NUMBER} targets base branch '${pr_base_ref:-<empty>}', not 'main'; refusing to run auto-merge." >&2
  exit 1
fi

if [ "$pr_state" != "open" ]; then
  echo "::error::Pull request #${PR_NUMBER} is not open (state: '${pr_state:-<empty>}'); refusing to run auto-merge." >&2
  exit 1
fi

if [ "$REJECT_DRAFT" -eq 1 ] && [ "$pr_draft" = "true" ]; then
  echo "::error::Pull request #${PR_NUMBER} is a draft; refusing workflow_dispatch auto-merge." >&2
  exit 1
fi

if [ -z "$pr_head_sha" ] || [ -z "$pr_head_ref" ] || [ -z "$pr_html_url" ]; then
  echo "::error::Pull request #${PR_NUMBER} is missing required metadata (head.sha, head.ref, or html_url)." >&2
  exit 1
fi

write_multiline_output() {
  local key="$1"
  local value="$2"
  local delimiter=""
  if [ -r /proc/sys/kernel/random/uuid ]; then
    delimiter="EOF_$(tr -d '-' </proc/sys/kernel/random/uuid)"
  else
    delimiter="EOF_$(date +%s)_$$"
  fi
  {
    printf '%s<<%s\n' "$key" "$delimiter"
    printf '%s\n' "$value"
    printf '%s\n' "$delimiter"
  } >> "$GITHUB_OUTPUT_FILE"
}

if [ -n "$GITHUB_OUTPUT_FILE" ]; then
  {
    printf 'number=%s\n' "$PR_NUMBER"
    printf 'state=%s\n' "$pr_state"
    printf 'draft=%s\n' "$pr_draft"
    printf 'base_ref=%s\n' "$pr_base_ref"
    printf 'head_ref=%s\n' "$pr_head_ref"
    printf 'head_sha=%s\n' "$pr_head_sha"
    printf 'author=%s\n' "$pr_author"
    printf 'head_repo=%s\n' "$pr_head_repo"
    printf 'html_url=%s\n' "$pr_html_url"
  } >> "$GITHUB_OUTPUT_FILE"
  write_multiline_output "title" "$pr_title"
  write_multiline_output "body" "$pr_body"
fi

echo "Verified PR #${PR_NUMBER} metadata: author=${pr_author}, head_repo=${pr_head_repo}, base=${pr_base_ref}, state=${pr_state}, draft=${pr_draft}, head_sha=${pr_head_sha}"
