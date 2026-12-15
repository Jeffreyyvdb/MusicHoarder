#!/usr/bin/env bash
# Audits or applies GitHub repository ruleset 16612368 protecting `main` against the versioned
# definition in .github/rulesets/main.json.
#
# Usage:
#   bash scripts/sync-main-ruleset.sh --check   # Read-only diff against live ruleset 16612368
#   bash scripts/sync-main-ruleset.sh --apply   # Update live ruleset 16612368 from .github/rulesets/main.json
#
# Note: Run --apply only after any PR adding newly required checks (such as ci-gate or merge_group
# support) has merged to `main`, so queued PRs do not wait on a check that does not yet exist.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
RULESET_FILE="${RULESET_FILE:-$ROOT/.github/rulesets/main.json}"
REPO="${REPO:-Jeffreyyvdb/MusicHoarder}"
RULESET_ID="${RULESET_ID:-16612368}"
API_ENDPOINT="repos/${REPO}/rulesets/${RULESET_ID}"

usage() {
  cat <<'EOF'
Usage: bash scripts/sync-main-ruleset.sh [--check | --apply]

Options:
  --check   Compare live GitHub ruleset 16612368 against .github/rulesets/main.json (read-only).
  --apply   Update live GitHub ruleset 16612368 from .github/rulesets/main.json.
  -h, --help
            Show this help message.

Environment overrides:
  REPO          GitHub repository in owner/repo format (default: Jeffreyyvdb/MusicHoarder)
  RULESET_ID    GitHub ruleset ID (default: 16612368)
  RULESET_FILE  Path to ruleset JSON file (default: .github/rulesets/main.json)
EOF
}

mode=""
if [ "$#" -ne 1 ]; then
  usage >&2
  exit 2
fi

case "$1" in
  --check)
    mode="check"
    ;;
  --apply)
    mode="apply"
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

if ! command -v gh >/dev/null 2>&1; then
  echo "error: gh (GitHub CLI) is required on PATH" >&2
  exit 1
fi

if ! command -v jq >/dev/null 2>&1; then
  echo "error: jq is required on PATH" >&2
  exit 1
fi

if [ ! -f "$RULESET_FILE" ]; then
  echo "error: ruleset file not found: $RULESET_FILE" >&2
  exit 1
fi

if ! jq empty "$RULESET_FILE" >/dev/null 2>&1; then
  echo "error: ruleset file is not valid JSON: $RULESET_FILE" >&2
  exit 1
fi

# Project and canonically sort only the mutable ruleset fields so read-only GitHub API metadata
# (id, node_id, timestamps, _links, etc.) and array ordering do not cause false drift.
NORMALIZE_FILTER='
{
  name,
  target,
  enforcement,
  bypass_actors: ((.bypass_actors // []) | sort_by(.actor_type, .actor_id, .bypass_mode)),
  conditions: {
    ref_name: {
      include: ((.conditions.ref_name.include // []) | sort),
      exclude: ((.conditions.ref_name.exclude // []) | sort)
    }
  },
  rules: (
    (.rules // [])
    | map(
        if .type == "required_status_checks" then
          .parameters.required_status_checks |= ((. // []) | sort_by(.context, .integration_id))
          | .parameters.do_not_enforce_on_create = (.parameters.do_not_enforce_on_create // false)
          | .parameters.strict_required_status_checks_policy = (.parameters.strict_required_status_checks_policy // false)
        else
          .
        end
      )
    | sort_by(.type)
  )
}
'

tmp_dir=""
cleanup() {
  if [ -n "$tmp_dir" ] && [ -d "$tmp_dir" ]; then
    rm -rf "$tmp_dir"
  fi
}
trap cleanup EXIT

if [ "$mode" = "check" ]; then
  tmp_dir="$(mktemp -d)"
  live_raw="${tmp_dir}/live-raw.json"
  live_norm="${tmp_dir}/live.json"
  desired_norm="${tmp_dir}/desired.json"

  gh api \
    -H "Accept: application/vnd.github+json" \
    -H "X-GitHub-Api-Version: 2022-11-28" \
    "$API_ENDPOINT" > "$live_raw"

  jq -S "$NORMALIZE_FILTER" "$live_raw" > "$live_norm"
  jq -S "$NORMALIZE_FILTER" "$RULESET_FILE" > "$desired_norm"

  rel_file="${RULESET_FILE#"$ROOT"/}"
  if diff -u --label "live:${REPO}#${RULESET_ID}" --label "desired:${rel_file}" "$live_norm" "$desired_norm"; then
    echo "ruleset ${RULESET_ID} matches ${rel_file} ✓"
    exit 0
  else
    diff_status=$?
    if [ "$diff_status" -eq 1 ]; then
      echo "ruleset ${RULESET_ID} has drifted from ${rel_file} (run with --apply after merging required-check changes to main)" >&2
    fi
    exit "$diff_status"
  fi
fi

gh api \
  --method PUT \
  -H "Accept: application/vnd.github+json" \
  -H "X-GitHub-Api-Version: 2022-11-28" \
  "$API_ENDPOINT" \
  --input "$RULESET_FILE" >/dev/null

echo "updated ruleset ${RULESET_ID} on ${REPO} from ${RULESET_FILE#"$ROOT"/} ✓"
