#!/usr/bin/env bash
#
# Evaluates whether a Dependabot pull request is eligible for auto-merge.
#
# Policy enforced:
#   - Only `bun` updates under `/frontend` targeting `main` are in scope.
#   - Draft pull requests are never eligible.
#   - Only `version-update:semver-patch` and `version-update:semver-minor` are allowed.
#     Major updates (`version-update:semver-major`) and unknown/empty update types are blocked.
#   - Pre-1.0 (`0.x`) minor bumps (e.g. `0.85.0` -> `0.86.0`) are treated as potentially breaking
#     per SemVer 2.0.0 and blocked, both for single-package updates (`previous-version`/`new-version`)
#     and for grouped PRs (by inspecting markdown version tables in the PR body).
#   - Conventional Commit breaking-change markers (`!:` in the PR title or `BREAKING CHANGE:` /
#     `BREAKING-CHANGE:` in the PR body) are blocked.
#
# Inputs (via environment variables):
#   DEPENDABOT_ECOSYSTEM         dependabot/fetch-metadata `package-ecosystem`
#   DEPENDABOT_DIRECTORY         dependabot/fetch-metadata `directory`
#   DEPENDABOT_UPDATE_TYPE       dependabot/fetch-metadata `update-type`
#   DEPENDABOT_TARGET_BRANCH     dependabot/fetch-metadata `target-branch` (optional; defaults to main)
#   DEPENDABOT_PREVIOUS_VERSION  dependabot/fetch-metadata `previous-version` (optional)
#   DEPENDABOT_NEW_VERSION       dependabot/fetch-metadata `new-version` (optional)
#   DEPENDABOT_DEPENDENCY_NAMES  dependabot/fetch-metadata `dependency-names` (optional)
#   DEPENDABOT_DEPENDENCY_GROUP  dependabot/fetch-metadata `dependency-group` (optional)
#   PR_TITLE                     Pull request title (optional)
#   PR_BODY                      Pull request body (optional)
#   PR_DRAFT                     "true" if the PR is a draft (optional)
#
# Usage:
#   bash scripts/dependabot-auto-merge-policy.sh [--github-output <file>]
set -euo pipefail

GITHUB_OUTPUT_FILE=""

while [ "$#" -gt 0 ]; do
  case "$1" in
    --github-output)
      if [ "$#" -lt 2 ]; then
        echo "error: --github-output requires a file path" >&2
        exit 2
      fi
      GITHUB_OUTPUT_FILE="$2"
      shift 2
      ;;
    -h|--help)
      sed -n '2,32p' "$0"
      exit 0
      ;;
    *)
      echo "error: unknown argument '$1'" >&2
      exit 2
      ;;
  esac
done

emit_result() {
  local eligible="$1"
  local category="$2"
  local reason="$3"

  printf 'eligible=%s\n' "$eligible"
  printf 'category=%s\n' "$category"
  printf 'reason=%s\n' "$reason"

  if [ -n "$GITHUB_OUTPUT_FILE" ]; then
    {
      printf 'eligible=%s\n' "$eligible"
      printf 'category=%s\n' "$category"
      printf 'reason=%s\n' "$reason"
    } >> "$GITHUB_OUTPUT_FILE"
  fi
}

trim() {
  local s="$1"
  s="${s#"${s%%[![:space:]]*}"}"
  s="${s%"${s##*[![:space:]]}"}"
  printf '%s' "$s"
}

# Parses `major.minor` from a semver-like string (with optional leading `v` or backticks).
# Prints "<major> <minor>" on stdout and returns 0, or returns 1 if not semver-like.
parse_major_minor() {
  local raw="$1"
  local clean
  clean="$(trim "$raw")"
  clean="${clean#\`}"
  clean="${clean%\`}"
  clean="${clean#v}"
  if [[ "$clean" =~ ^([0-9]+)\.([0-9]+)(\.[0-9]+)?([+-].*)?$ ]]; then
    printf '%s %s' "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}"
    return 0
  fi
  return 1
}

# Checks whether transitioning from old_ver to new_ver is a major bump or a pre-1.0 (0.x) minor bump.
# Prints a human-readable reason and returns 0 if breaking; returns 1 if safe.
check_version_pair_breaking() {
  local pkg_label="$1"
  local old_ver="$2"
  local new_ver="$3"
  local old_pair new_pair old_major old_minor new_major new_minor

  if ! old_pair="$(parse_major_minor "$old_ver")"; then
    return 1
  fi
  if ! new_pair="$(parse_major_minor "$new_ver")"; then
    return 1
  fi

  read -r old_major old_minor <<< "$old_pair"
  read -r new_major new_minor <<< "$new_pair"

  if [ "$old_major" != "$new_major" ]; then
    printf 'Major version bump detected%s (%s -> %s); manual review is required.' "$pkg_label" "$old_ver" "$new_ver"
    return 0
  fi

  if [ "$old_major" = "0" ] && [ "$old_minor" != "$new_minor" ]; then
    printf 'Pre-1.0 (0.x) minor bump detected%s (%s -> %s), which may contain breaking changes per SemVer; manual review is required.' "$pkg_label" "$old_ver" "$new_ver"
    return 0
  fi

  return 1
}

# Scans a grouped Dependabot PR body markdown table (e.g. `| [pkg](url) | 0.85.0 | 0.86.0 |`)
# for any major bump or pre-1.0 (0.x) minor bump.
scan_body_for_breaking_versions() {
  local body="$1"
  local line col1 col2 col3 pkg_name reason

  while IFS= read -r line; do
    line="${line%$'\r'}"
    # Match markdown table rows with at least 3 columns: | package | from | to |
    if [[ "$line" =~ ^[[:space:]]*\|([^|]+)\|([^|]+)\|([^|]+)\| ]]; then
      col1="$(trim "${BASH_REMATCH[1]}")"
      col2="$(trim "${BASH_REMATCH[2]}")"
      col3="$(trim "${BASH_REMATCH[3]}")"

      # Skip header / separator rows.
      if [[ "$col2" == "---"* || "$col2" == ":---"* || "$col2" == "From" || "$col2" == "from" ]]; then
        continue
      fi

      pkg_name="$col1"
      if [[ "$pkg_name" =~ ^\[([^\]]+)\]\(.*\)$ ]]; then
        pkg_name="${BASH_REMATCH[1]}"
      fi

      if reason="$(check_version_pair_breaking " for ${pkg_name}" "$col2" "$col3")"; then
        printf '%s' "$reason"
        return 0
      fi
    fi
  done <<< "$body"

  return 1
}

ecosystem="${DEPENDABOT_ECOSYSTEM:-}"
directory="${DEPENDABOT_DIRECTORY:-}"
update_type="${DEPENDABOT_UPDATE_TYPE:-}"
target_branch="${DEPENDABOT_TARGET_BRANCH:-main}"
previous_version="${DEPENDABOT_PREVIOUS_VERSION:-}"
new_version="${DEPENDABOT_NEW_VERSION:-}"
dependency_names="${DEPENDABOT_DEPENDENCY_NAMES:-}"
pr_title="${PR_TITLE:-}"
pr_body="${PR_BODY:-}"
pr_draft="${PR_DRAFT:-false}"

if [ "${pr_draft,,}" = "true" ]; then
  emit_result "false" "draft" "Pull request is a draft; skipping auto-merge."
  exit 0
fi

if [ "$ecosystem" != "bun" ] || [ "$directory" != "/frontend" ]; then
  emit_result "false" "out-of-scope" "Auto-merge is scoped to bun updates in /frontend (got ecosystem='${ecosystem:-<empty>}', directory='${directory:-<empty>}')."
  exit 0
fi

if [ -n "$target_branch" ] && [ "$target_branch" != "main" ]; then
  emit_result "false" "target-branch" "Auto-merge only targets 'main' (got target-branch='${target_branch}')."
  exit 0
fi

# Check Conventional Commit breaking-change indicator in PR title (e.g. `fix(deps)!: ...`).
if [[ "$pr_title" =~ ^[a-z]+(\([^()]+\))?!:[[:space:]] ]]; then
  emit_result "false" "breaking" "PR title declares a Conventional Commit breaking change ('!:'); manual review is required."
  exit 0
fi

# Check explicit BREAKING CHANGE footer/marker in PR body.
if printf '%s\n' "$pr_body" | grep -Eq '^[[:space:]]*BREAKING[ -]CHANGE:[[:space:]]'; then
  emit_result "false" "breaking" "PR body contains a BREAKING CHANGE notice; manual review is required."
  exit 0
fi

case "$update_type" in
  version-update:semver-major)
    emit_result "false" "breaking" "Major version update (${update_type}) is blocked from auto-merge and requires manual review."
    exit 0
    ;;
  version-update:semver-minor|version-update:semver-patch)
    ;;
  *)
    emit_result "false" "breaking" "Unsupported or unknown Dependabot update-type '${update_type:-<empty>}'; manual review is required."
    exit 0
    ;;
esac

# Check single-package version pair when provided by dependabot/fetch-metadata.
if [ -n "$previous_version" ] && [ -n "$new_version" ]; then
  pkg_label=""
  if [ -n "$dependency_names" ]; then
    pkg_label=" for ${dependency_names}"
  fi
  if breaking_reason="$(check_version_pair_breaking "$pkg_label" "$previous_version" "$new_version")"; then
    emit_result "false" "breaking" "$breaking_reason"
    exit 0
  fi
elif [ "$update_type" = "version-update:semver-minor" ] && [ -n "$previous_version" ]; then
  if old_pair="$(parse_major_minor "$previous_version")"; then
    read -r old_major _ <<< "$old_pair"
    if [ "$old_major" = "0" ]; then
      emit_result "false" "breaking" "Pre-1.0 (0.x) minor update from ${previous_version} may contain breaking changes; manual review is required."
      exit 0
    fi
  fi
fi

# For grouped PRs (or whenever the PR body includes a version table), scan every package row.
if [ -n "$pr_body" ]; then
  if body_reason="$(scan_body_for_breaking_versions "$pr_body")"; then
    emit_result "false" "breaking" "$body_reason"
    exit 0
  fi
fi

emit_result "true" "eligible" "Eligible frontend bun ${update_type} targeting main."
