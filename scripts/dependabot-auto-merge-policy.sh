#!/usr/bin/env bash
#
# Evaluates whether a Dependabot pull request is eligible for auto-merge.
#
# Policy enforced:
#   - Only updates targeting `main` in the 8 `ci-gate`-covered `.github/dependabot.yml` entries
#     are in scope:
#       * `bun` in `/frontend` and `/perf`
#       * `pip` in `/sidecars/spotiflac` and `/`
#       * `nuget` in `/`, `/MusicHoarder.Api`, `/MusicHoarder.Api.Tests`,
#         `/MusicHoarder.AppHost`, `/MusicHoarder.ServiceDefaults`, and `/perf/seed`
#       * `docker` in `/`, `/frontend`, and `/sidecars/spotiflac`
#     Excluded entries (`github-actions`, `pip` in `/invariants`, `bun` in `/mobile`, `gradle`
#     in `/mobile/android` and `/mobile/plugin/android`) are out of scope.
#   - Draft pull requests are never eligible.
#   - Only `version-update:semver-patch`, `version-update:semver-minor`, and verified Docker
#     digest-only updates (empty `update-type` for `docker` where versions are differing 7-char or
#     64-char hex digests in metadata or the PR body) are allowed. Major updates
#     (`version-update:semver-major`) and unknown/unverified update types are blocked.
#   - Pre-1.0 (`0.x`) minor bumps (e.g. `0.85.0` -> `0.86.0`) are treated as potentially breaking
#     per SemVer 2.0.0 and blocked, both for single-package updates (`previous-version`/`new-version`)
#     and for grouped PRs (by inspecting the versions listed in the PR body). A grouped PR whose body
#     does not show the versions of every package is blocked.
#   - Conventional Commit breaking-change markers (`!:` in the PR title or `BREAKING CHANGE:` /
#     `BREAKING-CHANGE:` in the PR body) and breaking-change headings in embedded release notes or
#     changelogs (HTML `<h1>`–`<h6>` or Markdown `#`–`######` headings, excluding negated headings
#     such as `No breaking changes`, `Without breaking changes`, and `Non-breaking changes`) are
#     blocked.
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

# Parses `major.minor` from a 2-to-4-segment SemVer or PEP 440 version string
# (with optional leading `v` or backticks).
# Prints "<major> <minor>" on stdout and returns 0, or returns 1 if not parseable.
parse_major_minor() {
  local raw="$1"
  local clean
  clean="$(trim "$raw")"
  clean="${clean#\`}"
  clean="${clean%\`}"
  clean="${clean#v}"
  if [[ "$clean" =~ ^([0-9]+)\.([0-9]+)(\.[0-9]+){0,2}((a|b|rc)[0-9]+)?(\.post[0-9]+)?(\.dev[0-9]+)?([+-].*)?$ ]]; then
    printf '%s %s' "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}"
    return 0
  fi
  return 1
}

# Normalizes a candidate hex digest by trimming whitespace, stripping optional backticks
# and an optional `sha256:` prefix, and lowercasing.
normalize_hex_digest() {
  local clean
  clean="$(trim "$1")"
  clean="${clean#\`}"
  clean="${clean%\`}"
  clean="${clean#sha256:}"
  printf '%s' "${clean,,}"
}

# Returns 0 if the input is a 7-character or 64-character hexadecimal digest (with optional
# surrounding whitespace, backticks, or `sha256:` prefix); returns 1 otherwise.
is_hex_digest() {
  local clean
  clean="$(normalize_hex_digest "$1")"
  [[ "$clean" =~ ^([0-9a-f]{7}|[0-9a-f]{64})$ ]]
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

# Lists every update the PR body names, as `<kind> TAB <package> TAB <from> TAB <to>` lines, where
# `<kind>` is `update` or `pinned` (with `<from>` set to `-` for pinned entries so `IFS=$'\t' read`
# never collapses empty fields). Dependabot writes them as a table (`| [pkg](url) | 0.85.0 | 0.86.0 |`),
# as present/past-tense update sentences (`Updates `pkg` from 0.85.0 to 0.86.0`,
# `Updated [pkg](url) from 1.21.0 to 1.22.0.`, `Bumps oven/bun from `da81667` to `7e14789`.`),
# or as transitive pin sentences (`Pinned [pkg](url) at 17.0.2.`, ``Pinned `pkg` at 11.1.0.``,
# `Pinned pkg at 18.1.2.`).
list_body_updates() {
  local body="$1"
  # shellcheck disable=SC2016 # the backticks are Markdown, not a command
  local prose_re='^(Updates|Updated|Bumps|Bumped) (`([^`]+)`|\[([^]]+)\]\([^)]*\)|([^[:space:]`[][^[:space:]]*)) from ([^[:space:]]+) to ([^[:space:]]+)$'
  # shellcheck disable=SC2016 # the backticks are Markdown, not a command
  local pinned_re='^(Pinned|Pins) (`([^`]+)`|\[([^]]+)\]\([^)]*\)|([^[:space:]`[][^[:space:]]*)) at ([^[:space:]]+)$'
  local line kind pkg_name from to

  while IFS= read -r line; do
    line="$(trim "$line")"
    if [[ "$line" =~ ^\|([^|]+)\|([^|]+)\|([^|]+)\| ]]; then
      kind="update"
      pkg_name="$(trim "${BASH_REMATCH[1]}")"
      from="$(trim "${BASH_REMATCH[2]}")"
      to="$(trim "${BASH_REMATCH[3]}")"

      # Skip header / separator rows.
      if [[ "$from" == "---"* || "$from" == ":---"* || "$from" == "From" || "$from" == "from" ]]; then
        continue
      fi
      if [[ "$pkg_name" =~ ^\[([^]]+)\]\(.*\)$ ]]; then
        pkg_name="${BASH_REMATCH[1]}"
      fi
      pkg_name="${pkg_name#\`}"
      pkg_name="${pkg_name%\`}"
    elif [[ "$line" =~ $prose_re ]]; then
      kind="update"
      pkg_name="${BASH_REMATCH[3]}${BASH_REMATCH[4]}${BASH_REMATCH[5]}"
      from="${BASH_REMATCH[6]}"
      to="${BASH_REMATCH[7]%.}"
    elif [[ "$line" =~ $pinned_re ]]; then
      kind="pinned"
      pkg_name="${BASH_REMATCH[3]}${BASH_REMATCH[4]}${BASH_REMATCH[5]}"
      from="-"
      to="${BASH_REMATCH[6]%.}"
    else
      continue
    fi
    printf '%s\t%s\t%s\t%s\n' "$kind" "$pkg_name" "$from" "$to"
  done <<< "$body"
}

ecosystem="${DEPENDABOT_ECOSYSTEM:-}"
directory="${DEPENDABOT_DIRECTORY:-}"
update_type="${DEPENDABOT_UPDATE_TYPE:-}"
target_branch="${DEPENDABOT_TARGET_BRANCH:-main}"
previous_version="${DEPENDABOT_PREVIOUS_VERSION:-}"
new_version="${DEPENDABOT_NEW_VERSION:-}"
dependency_names="${DEPENDABOT_DEPENDENCY_NAMES:-}"
dependency_group="${DEPENDABOT_DEPENDENCY_GROUP:-}"
pr_title="${PR_TITLE:-}"
pr_body="${PR_BODY:-}"
pr_draft="${PR_DRAFT:-false}"

if [ "${pr_draft,,}" = "true" ]; then
  emit_result "false" "draft" "Pull request is a draft; skipping auto-merge."
  exit 0
fi

case "${ecosystem}:${directory}" in
  bun:/frontend|bun:/perf|pip:/sidecars/spotiflac|pip:/|docker:/|docker:/frontend|docker:/sidecars/spotiflac)
    ;;
  # Not nuget:/.config: CI never restores those tools, so a bump would first run in the deploy workflow.
  nuget:/|nuget:/MusicHoarder.Api|nuget:/MusicHoarder.Api.Tests|nuget:/MusicHoarder.AppHost|nuget:/MusicHoarder.ServiceDefaults|nuget:/perf/seed)
    ;;
  *)
    emit_result "false" "out-of-scope" "Auto-merge is scoped to CI-gated ecosystems/directories (got ecosystem='${ecosystem:-<empty>}', directory='${directory:-<empty>}')."
    exit 0
    ;;
esac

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

# Check breaking-change headings in embedded release notes or changelogs (HTML or Markdown),
# ignoring negated headings such as "No breaking changes" or "Non-breaking changes".
if printf '%s\n' "$pr_body" \
  | grep -Ei '(<h[1-6][^>]*>(.*[^[:alnum:]])?breaking[ -]changes?([^[:alnum:]].*)?</h[1-6]>|^[[:space:]]*#{1,6}[[:space:]]+(.*[^[:alnum:]])?breaking[ -]changes?([^[:alnum:]]|$))' \
  | grep -Eiv '(^|[^[:alnum:]])(no|without|non)[[:space:]-]+breaking[ -]changes?([^[:alnum:]]|$)' \
  >/dev/null; then
  emit_result "false" "breaking" "PR body contains a breaking-change heading in release notes or changelog; manual review is required."
  exit 0
fi

effective_update_type="$update_type"
require_body_digest_verification="false"

case "$update_type" in
  version-update:semver-major)
    emit_result "false" "breaking" "Major version update (${update_type}) is blocked from auto-merge and requires manual review."
    exit 0
    ;;
  version-update:semver-minor|version-update:semver-patch)
    ;;
  "")
    if [ "$ecosystem" != "docker" ]; then
      emit_result "false" "breaking" "Unsupported or unknown Dependabot update-type '<empty>'; manual review is required."
      exit 0
    fi
    if [ -z "$dependency_group" ]; then
      prev_trimmed="$(trim "$previous_version")"
      new_trimmed="$(trim "$new_version")"
      if is_hex_digest "$previous_version" && is_hex_digest "$new_version"; then
        if [ "$(normalize_hex_digest "$previous_version")" = "$(normalize_hex_digest "$new_version")" ]; then
          emit_result "false" "breaking" "Unsupported or unknown Dependabot update-type '<empty>' for docker (expected differing hex digests, got '${previous_version:-<empty>}' -> '${new_version:-<empty>}'); manual review is required."
          exit 0
        fi
      elif [ -n "$prev_trimmed" ] && [ "$prev_trimmed" != "$new_trimmed" ]; then
        emit_result "false" "breaking" "Unsupported or unknown Dependabot update-type '<empty>' for docker (expected differing hex digests, got '${previous_version:-<empty>}' -> '${new_version:-<empty>}'); manual review is required."
        exit 0
      else
        require_body_digest_verification="true"
      fi
    fi
    effective_update_type="digest-update"
    ;;
  *)
    emit_result "false" "breaking" "Unsupported or unknown Dependabot update-type '${update_type}'; manual review is required."
    exit 0
    ;;
esac

# Check single-package version pair when provided by dependabot/fetch-metadata.
if [ -n "$previous_version" ] && [ -n "$new_version" ]; then
  pkg_label=""
  if [ -n "$dependency_names" ]; then
    pkg_label=" for ${dependency_names}"
  fi
  if [ "$effective_update_type" != "digest-update" ]; then
    if ! parse_major_minor "$previous_version" >/dev/null || ! parse_major_minor "$new_version" >/dev/null; then
      emit_result "false" "breaking" "Unable to parse semver versions${pkg_label} (${previous_version} -> ${new_version}); manual review is required."
      exit 0
    fi
  fi
  if breaking_reason="$(check_version_pair_breaking "$pkg_label" "$previous_version" "$new_version")"; then
    emit_result "false" "breaking" "$breaking_reason"
    exit 0
  fi
elif [ "$effective_update_type" != "digest-update" ] && { [ -n "$previous_version" ] || [ -n "$new_version" ]; }; then
  pkg_label=""
  if [ -n "$dependency_names" ]; then
    pkg_label=" for ${dependency_names}"
  fi
  if [ -n "$previous_version" ]; then
    if old_pair="$(parse_major_minor "$previous_version")"; then
      if [ "$update_type" = "version-update:semver-minor" ]; then
        read -r old_major _ <<< "$old_pair"
        if [ "$old_major" = "0" ]; then
          emit_result "false" "breaking" "Pre-1.0 (0.x) minor update from ${previous_version} may contain breaking changes; manual review is required."
          exit 0
        fi
      fi
    else
      emit_result "false" "breaking" "Unable to parse semver version${pkg_label} (${previous_version}); manual review is required."
      exit 0
    fi
  fi
  if [ -n "$new_version" ]; then
    if ! parse_major_minor "$new_version" >/dev/null; then
      emit_result "false" "breaking" "Unable to parse semver version${pkg_label} (${new_version}); manual review is required."
      exit 0
    fi
  fi
fi

# Check every update the PR body lists.
declare -A verified_updates=()
declare -A verified_digest_updates=()
while IFS=$'\t' read -r kind pkg_name from to; do
  [ -n "$pkg_name" ] || continue
  if [ "$kind" = "pinned" ]; then
    if pin_pair="$(parse_major_minor "$to")"; then
      read -r pin_major _ <<< "$pin_pair"
      if [ "$pin_major" = "0" ]; then
        emit_result "false" "breaking" "Pre-1.0 (0.x) pinned package detected for ${pkg_name} (at ${to}) without a previous version; manual review is required."
        exit 0
      fi
      verified_updates["$pkg_name"]=1
    fi
    continue
  fi
  if body_reason="$(check_version_pair_breaking " for ${pkg_name}" "$from" "$to")"; then
    emit_result "false" "breaking" "$body_reason"
    exit 0
  fi
  if parse_major_minor "$from" >/dev/null && parse_major_minor "$to" >/dev/null; then
    verified_updates["$pkg_name"]=1
  elif [ "$ecosystem" = "docker" ] \
    && is_hex_digest "$from" \
    && is_hex_digest "$to" \
    && [ "$(normalize_hex_digest "$from")" != "$(normalize_hex_digest "$to")" ]; then
    verified_updates["$pkg_name"]=1
    verified_digest_updates["$pkg_name"]=1
  fi
done <<< "$(list_body_updates "$pr_body")"

# A grouped PR carries no versions in its metadata, so the body is the only evidence that no package makes
# a breaking jump. Fail closed when it does not show the versions of one of them.
if [ -n "$dependency_group" ]; then
  if [ -z "$(trim "$dependency_names")" ]; then
    emit_result "false" "breaking" "The grouped update names no packages, so their versions cannot be checked; manual review is required."
    exit 0
  fi
  IFS=',' read -ra grouped_names <<< "$dependency_names"
  has_grouped_name="false"
  for pkg_name in "${grouped_names[@]}"; do
    pkg_name="$(trim "$pkg_name")"
    [ -n "$pkg_name" ] || continue
    has_grouped_name="true"
    if [ "$effective_update_type" = "digest-update" ]; then
      if [ -z "${verified_digest_updates["$pkg_name"]:-}" ]; then
        emit_result "false" "breaking" "The PR body does not show which versions ${pkg_name} moves between (expected differing hex digests); manual review is required."
        exit 0
      fi
    elif [ -z "${verified_updates["$pkg_name"]:-}" ]; then
      emit_result "false" "breaking" "The PR body does not show which versions ${pkg_name} moves between; manual review is required."
      exit 0
    fi
  done
  if [ "$has_grouped_name" != "true" ]; then
    emit_result "false" "breaking" "The grouped update names no packages, so their versions cannot be checked; manual review is required."
    exit 0
  fi
elif [ "$require_body_digest_verification" = "true" ]; then
  if [ -z "$(trim "$dependency_names")" ]; then
    emit_result "false" "breaking" "Unsupported or unknown Dependabot update-type '<empty>' for docker: no dependency names provided to verify hex digests in PR body; manual review is required."
    exit 0
  fi
  IFS=',' read -ra digest_names <<< "$dependency_names"
  has_digest_name="false"
  for pkg_name in "${digest_names[@]}"; do
    pkg_name="$(trim "$pkg_name")"
    [ -n "$pkg_name" ] || continue
    has_digest_name="true"
    if [ -z "${verified_digest_updates["$pkg_name"]:-}" ]; then
      emit_result "false" "breaking" "Unsupported or unknown Dependabot update-type '<empty>' for docker: PR body does not show differing hex digests for ${pkg_name}; manual review is required."
      exit 0
    fi
  done
  if [ "$has_digest_name" != "true" ]; then
    emit_result "false" "breaking" "Unsupported or unknown Dependabot update-type '<empty>' for docker: no dependency names provided to verify hex digests in PR body; manual review is required."
    exit 0
  fi
fi

emit_result "true" "eligible" "Eligible ${ecosystem} update in ${directory} (${effective_update_type}) targeting main."
