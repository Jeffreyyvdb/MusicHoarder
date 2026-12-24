#!/usr/bin/env bash
# Audits or applies GitHub repository ruleset 16612368 protecting `main` against the versioned
# definition in .github/rulesets/main.json.
#
# Usage:
#   bash scripts/sync-main-ruleset.sh --check                  # Read-only diff against live ruleset 16612368
#   bash scripts/sync-main-ruleset.sh --verify-checks          # Preflight: confirm required checks appeared in recent main check runs
#   bash scripts/sync-main-ruleset.sh --apply                  # Update live ruleset 16612368 from .github/rulesets/main.json
#   bash scripts/sync-main-ruleset.sh --apply --verify-checks  # Run preflight check verification before applying
#
# Note: Run --apply only after any PR adding newly required checks (such as ci-gate or merge_group
# support) has merged to `main`, so queued PRs do not wait on a check that does not yet exist.
#
# The ruleset has no merge_queue rule because GitHub offers merge queues only to repositories owned
# by an organization, and this one is owned by a user. Its one bypass actor (RepositoryRole 5) is
# the repository admin role.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
RULESET_FILE="${RULESET_FILE:-$ROOT/.github/rulesets/main.json}"
REPO="${REPO:-Jeffreyyvdb/MusicHoarder}"
RULESET_ID="${RULESET_ID:-16612368}"
PREFLIGHT_BRANCH="${PREFLIGHT_BRANCH:-main}"
PREFLIGHT_COMMITS="${PREFLIGHT_COMMITS:-10}"
API_ENDPOINT="repos/${REPO}/rulesets/${RULESET_ID}"

usage() {
  cat <<'EOF'
Usage: bash scripts/sync-main-ruleset.sh [--check | --verify-checks | --apply [--verify-checks]]

Options:
  --check          Compare live GitHub ruleset 16612368 against .github/rulesets/main.json (read-only).
                   Exits 0 when identical, 1 on ruleset drift, and 2 on API or usage errors.
  --verify-checks  Preflight verification: confirm required status checks from .github/rulesets/main.json
                   (e.g. ci-gate, conventional-commit) appeared in recent main check runs.
                   May be run standalone or combined with --apply.
  --apply          Update live GitHub ruleset 16612368 from .github/rulesets/main.json.
  -h, --help       Show this help message.

Environment overrides:
  REPO               GitHub repository in owner/repo format (default: Jeffreyyvdb/MusicHoarder)
  RULESET_ID         GitHub ruleset ID (default: 16612368)
  RULESET_FILE       Path to ruleset JSON file (default: .github/rulesets/main.json)
  PREFLIGHT_BRANCH   Branch to inspect during --verify-checks (default: main)
  PREFLIGHT_COMMITS  Number of recent commits/PRs to inspect during --verify-checks (default: 10)
EOF
}

mode=""
verify_checks=0

if [ "$#" -eq 0 ]; then
  usage >&2
  exit 2
fi

while [ "$#" -gt 0 ]; do
  case "$1" in
    --check)
      if [ -n "$mode" ] && [ "$mode" != "check" ]; then
        echo "error: --check cannot be combined with --${mode}" >&2
        usage >&2
        exit 2
      fi
      mode="check"
      ;;
    --apply)
      if [ -n "$mode" ] && [ "$mode" != "apply" ]; then
        echo "error: --apply cannot be combined with --${mode}" >&2
        usage >&2
        exit 2
      fi
      mode="apply"
      ;;
    --verify-checks)
      verify_checks=1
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
  shift
done

if [ "$mode" = "check" ] && [ "$verify_checks" -eq 1 ]; then
  echo "error: --check cannot be combined with --verify-checks" >&2
  usage >&2
  exit 2
fi

if [ -z "$mode" ] && [ "$verify_checks" -eq 0 ]; then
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

if [ ! -f "$RULESET_FILE" ]; then
  echo "error: ruleset file not found: $RULESET_FILE" >&2
  exit 2
fi

if ! jq empty "$RULESET_FILE" >/dev/null 2>&1; then
  echo "error: ruleset file is not valid JSON: $RULESET_FILE" >&2
  exit 2
fi

gh_api_get() {
  local endpoint="$1"
  gh api \
    -H "Accept: application/vnd.github+json" \
    -H "X-GitHub-Api-Version: 2022-11-28" \
    "$endpoint"
}

verify_required_checks() {
  local required_checks=()
  local ctx=""
  local sha=""
  local name=""
  local commits_json=""
  local pulls_json=""
  local checks_json=""
  local missing=()
  local joined=""
  local encoded_branch=""
  declare -A seen_checks=()
  declare -A inspected_shas=()

  while IFS= read -r ctx; do
    if [ -n "$ctx" ]; then
      required_checks+=("$ctx")
    fi
  done < <(jq -r '[.rules[]? | select(.type == "required_status_checks") | .parameters.required_status_checks[]?.context] | unique | .[]' "$RULESET_FILE")

  if [ "${#required_checks[@]}" -eq 0 ]; then
    echo "preflight check skipped: no required_status_checks declared in ${RULESET_FILE#"$ROOT"/}"
    return 0
  fi

  all_required_seen() {
    local req=""
    for req in "${required_checks[@]}"; do
      if [ -z "${seen_checks[$req]:-}" ]; then
        return 1
      fi
    done
    return 0
  }

  inspect_sha_check_runs() {
    local target_sha="$1"
    if [ -z "$target_sha" ] || [ -n "${inspected_shas[$target_sha]:-}" ]; then
      return 0
    fi
    inspected_shas["$target_sha"]=1

    if ! checks_json="$(gh_api_get "repos/${REPO}/commits/${target_sha}/check-runs?per_page=100")"; then
      echo "error: failed to fetch check runs for commit ${target_sha}" >&2
      return 2
    fi

    while IFS= read -r name; do
      if [ -n "$name" ]; then
        seen_checks["$name"]=1
      fi
    done < <(jq -r '.check_runs[]?.name // empty' <<< "$checks_json")
  }

  encoded_branch="$(jq -rn --arg v "$PREFLIGHT_BRANCH" '$v | @uri')"

  if ! commits_json="$(gh_api_get "repos/${REPO}/commits?sha=${encoded_branch}&per_page=${PREFLIGHT_COMMITS}")"; then
    echo "error: failed to list recent commits on branch '${PREFLIGHT_BRANCH}'" >&2
    return 2
  fi

  while IFS= read -r sha; do
    if [ -n "$sha" ]; then
      inspect_sha_check_runs "$sha"
      if all_required_seen; then
        break
      fi
    fi
  done < <(jq -r '.[].sha // empty' <<< "$commits_json")

  # Some required checks (such as conventional-commit) run on pull_request and merge_group rather
  # than push to main. If any required check has not yet been seen on main commits, inspect head
  # commits of recent pull requests targeting the branch.
  if ! all_required_seen; then
    if ! pulls_json="$(gh_api_get "repos/${REPO}/pulls?state=all&base=${encoded_branch}&sort=updated&direction=desc&per_page=${PREFLIGHT_COMMITS}")"; then
      echo "error: failed to list recent pull requests targeting branch '${PREFLIGHT_BRANCH}'" >&2
      return 2
    fi

    while IFS= read -r sha; do
      if [ -n "$sha" ]; then
        inspect_sha_check_runs "$sha"
        if all_required_seen; then
          break
        fi
      fi
    done < <(jq -r '.[].head.sha // empty' <<< "$pulls_json")
  fi

  for ctx in "${required_checks[@]}"; do
    if [ -z "${seen_checks[$ctx]:-}" ]; then
      missing+=("$ctx")
    fi
  done

  if [ "${#missing[@]}" -gt 0 ]; then
    printf -v joined '%s, ' "${missing[@]}"
    joined="${joined%, }"
    echo "error: preflight verification failed — required check(s) not observed in recent '${PREFLIGHT_BRANCH}' check runs: ${joined}" >&2
    return 1
  fi

  printf -v joined '%s, ' "${required_checks[@]}"
  joined="${joined%, }"
  echo "preflight check passed: observed required checks (${joined}) in recent '${PREFLIGHT_BRANCH}' check runs ✓"
}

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

  if ! gh_api_get "$API_ENDPOINT" > "$live_raw"; then
    echo "error: failed to fetch live ruleset ${RULESET_ID} from ${REPO}" >&2
    exit 2
  fi

  # GitHub leaves bypass_actors out for callers without write access to the ruleset, such as the
  # drift workflow's token. An absent list is unknown, not empty, so it is not compared.
  compare_filter="$NORMALIZE_FILTER"
  if jq -e 'has("bypass_actors") | not' "$live_raw" >/dev/null; then
    compare_filter="${NORMALIZE_FILTER} | del(.bypass_actors)"
    echo "note: bypass_actors is not visible to this token and was not compared" >&2
  fi

  jq -S "$compare_filter" "$live_raw" > "$live_norm"
  jq -S "$compare_filter" "$RULESET_FILE" > "$desired_norm"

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

if [ "$verify_checks" -eq 1 ]; then
  verify_required_checks
fi

if [ "$mode" != "apply" ]; then
  exit 0
fi

gh api \
  --method PUT \
  -H "Accept: application/vnd.github+json" \
  -H "X-GitHub-Api-Version: 2022-11-28" \
  "$API_ENDPOINT" \
  --input "$RULESET_FILE" >/dev/null

echo "updated ruleset ${RULESET_ID} on ${REPO} from ${RULESET_FILE#"$ROOT"/} ✓"
