#!/usr/bin/env bash
#
# Guards GitHub Actions workflows against:
#   1. Unconditional `cancel-in-progress: true` on workflows triggered by `push` to `main`,
#      `schedule`, or `workflow_run`.
#   2. Unfiltered shared top-level `concurrency.group` values on `workflow_run` workflows, which
#      allow failed, cancelled, non-push, or fork-PR completions to evict queued runs before
#      job-level `if:` conditions skip them.
#
# Rapid merges to `main`, overlapping scheduled runs, or `workflow_run` pipelines should let active
# runs finish so shared caches (NuGet, Bun, pip, Gradle, Buildx) stay warm, CodeQL SARIF uploads
# complete, and deployments finish cleanly, while superseded `pull_request` runs can still cancel:
#   cancel-in-progress: ${{ github.event_name == 'pull_request' }}
#
# For `workflow_run` workflows with top-level `concurrency`, route non-matching completions into a
# unique per-run group (for example, checking `github.event.workflow_run.conclusion` and falling
# back to `github.run_id`).
#
# Usage:
#   bash scripts/check-workflow-concurrency.sh [workflows-dir]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WORKFLOWS_DIR="${1:-$ROOT/.github/workflows}"

if [ ! -d "$WORKFLOWS_DIR" ]; then
  echo "::error::Workflows directory not found: $WORKFLOWS_DIR"
  exit 1
fi

shopt -s nullglob
files=("$WORKFLOWS_DIR"/*.yml "$WORKFLOWS_DIR"/*.yaml)
shopt -u nullglob

if [ "${#files[@]}" -eq 0 ]; then
  echo "::error::No workflow files found in $WORKFLOWS_DIR"
  exit 1
fi

fail=0
checked=0

# Sets the variable named by $1. The per-line calls use this instead of $(trim ...), because a
# command substitution forks a subshell and thousands of forks made this check take seconds.
trim_into() {
  local s="$2"
  s="${s#"${s%%[![:space:]]*}"}"
  printf -v "$1" '%s' "${s%"${s##*[![:space:]]}"}"
}

trim() {
  local s="$1"
  s="${s#"${s%%[![:space:]]*}"}"
  s="${s%"${s##*[![:space:]]}"}"
  printf '%s' "$s"
}

strip_quotes() {
  local s="$1"
  if [[ "$s" == \"*\" && "${#s}" -ge 2 ]]; then
    s="${s#\"}"
    s="${s%\"}"
  elif [[ "$s" == \'*\' && "${#s}" -ge 2 ]]; then
    s="${s#\'}"
    s="${s%\'}"
  fi
  printf '%s' "$s"
}

pattern_matches_main() {
  local pat="$1"
  if [ -z "$pat" ] || [[ "$pat" == \!* ]]; then
    return 1
  fi
  # shellcheck disable=SC2053
  [[ "main" == $pat ]]
}

workflow_run_group_is_safe() {
  local group="$1"
  local has_expr=0
  local has_run_id=0
  local has_conditional=0
  local has_wf_run_filter=0

  if [[ "$group" == *"\${{"* && "$group" == *"}}"* ]]; then
    has_expr=1
  fi
  if [ "$has_expr" -eq 1 ] && [[ "$group" =~ (github\.run_id|github\.event\.workflow_run\.id) ]]; then
    has_run_id=1
  fi
  if [[ "$group" == *'&&'* || "$group" == *'||'* ]]; then
    has_conditional=1
  fi
  if [ "$has_expr" -eq 1 ] && [[ "$group" =~ github\.event\.workflow_run\.conclusion ]]; then
    has_wf_run_filter=1
  fi

  if [ "$has_run_id" -eq 0 ]; then
    return 1
  fi
  if [ "$has_conditional" -eq 1 ] && [ "$has_wf_run_filter" -eq 0 ]; then
    return 1
  fi
  return 0
}

check_file() {
  local file="$1"
  local rel="${file#"$ROOT"/}"
  local in_on=0
  local on_indent=-1
  local in_push=0
  local push_sub_indent=-1
  local push_subkey=""
  local push_has_branches=0
  local push_branches_match_main=0
  local push_branches_ignore_main=0
  local push_has_tags=0
  local triggers_push_main=0
  local triggers_schedule=0
  local triggers_workflow_run=0
  local in_concurrency=0
  local concurrency_indent=-1
  local has_top_level_group=0
  local top_level_group=""
  local in_top_group_block=0
  local top_group_block_indent=-1
  local unconditional_cancel=0
  local in_block_scalar=0
  local block_scalar_indent=-1
  local file_fail=0
  local line stripped indent no_comment rhs inner key val val_lc item sub_rhs reasons
  local -a reason_list=()

  parse_inline_concurrency() {
    local inline="$1"
    local is_top_level="$2"
    local group_val=""

    if [[ "$inline" =~ (^|,)[[:space:]]*[\'\"]?cancel-in-progress[\'\"]?[[:space:]]*:[[:space:]]*[\'\"]?[Tt][Rr][Uu][Ee][\'\"]?[[:space:]]*(,|$) ]]; then
      unconditional_cancel=1
    fi

    if [ "$is_top_level" -eq 1 ] && [[ "$inline" =~ (^|,)[[:space:]]*[\'\"]?group[\'\"]?[[:space:]]*:[[:space:]]*(.*)$ ]]; then
      group_val="${BASH_REMATCH[2]}"
      if [[ "$group_val" =~ ^(.*),[[:space:]]*[\'\"]?cancel-in-progress[\'\"]?[[:space:]]*:.*$ ]]; then
        group_val="${BASH_REMATCH[1]}"
      fi
      has_top_level_group=1
      top_level_group="$(strip_quotes "$(trim "$group_val")")"
    fi
  }

  finalize_push() {
    if [ "$in_push" -eq 1 ]; then
      if [ "$push_has_branches" -eq 1 ]; then
        if [ "$push_branches_match_main" -eq 1 ] && [ "$push_branches_ignore_main" -eq 0 ]; then
          triggers_push_main=1
        fi
      elif [ "$push_has_tags" -eq 0 ] && [ "$push_branches_ignore_main" -eq 0 ]; then
        triggers_push_main=1
      fi
      in_push=0
      push_sub_indent=-1
      push_subkey=""
    fi
  }

  while IFS= read -r line || [ -n "$line" ]; do
    # Strip trailing CR for CRLF safety.
    line="${line%$'\r'}"

    # Skip blank lines and full-line comments.
    trim_into stripped "$line"
    if [ -z "$stripped" ] || [[ "$stripped" == \#* ]]; then
      continue
    fi

    indent="${line%%[^ ]*}"
    indent="${#indent}"
    trim_into no_comment "${stripped%%#*}"

    if [ "$in_top_group_block" -eq 1 ]; then
      if [ "$indent" -gt "$top_group_block_indent" ]; then
        if [ -n "$no_comment" ]; then
          if [ -n "$top_level_group" ]; then
            top_level_group="${top_level_group} ${no_comment}"
          else
            top_level_group="$no_comment"
          fi
        fi
        continue
      fi
      in_top_group_block=0
      top_group_block_indent=-1
    fi

    if [ "$in_block_scalar" -eq 1 ]; then
      if [ "$indent" -gt "$block_scalar_indent" ]; then
        continue
      fi
      in_block_scalar=0
      block_scalar_indent=-1
    fi

    if [ "$in_on" -eq 1 ]; then
      if [ "$indent" -eq 0 ]; then
        finalize_push
        in_on=0
        on_indent=-1
      else
        if [ "$on_indent" -eq -1 ]; then
          on_indent="$indent"
        fi

        if [ "$indent" -eq "$on_indent" ]; then
          finalize_push
          if [[ "$no_comment" == *:* ]]; then
            key="$(strip_quotes "$(trim "${no_comment%%:*}")")"
            if [ "$key" = "schedule" ]; then
              triggers_schedule=1
            elif [ "$key" = "workflow_run" ]; then
              triggers_workflow_run=1
            elif [ "$key" = "push" ]; then
              in_push=1
              push_sub_indent=-1
              push_subkey=""
              push_has_branches=0
              push_branches_match_main=0
              push_branches_ignore_main=0
              push_has_tags=0
            fi
          elif [[ "$no_comment" =~ ^-[[:space:]]*(.+)$ ]]; then
            item="$(strip_quotes "$(trim "${BASH_REMATCH[1]}")")"
            if [ "$item" = "push" ]; then
              triggers_push_main=1
            elif [ "$item" = "schedule" ]; then
              triggers_schedule=1
            elif [ "$item" = "workflow_run" ]; then
              triggers_workflow_run=1
            fi
          fi
        elif [ "$in_push" -eq 1 ] && [ "$indent" -gt "$on_indent" ]; then
          if [ "$push_sub_indent" -eq -1 ]; then
            push_sub_indent="$indent"
          fi

          if [ "$indent" -eq "$push_sub_indent" ]; then
            if [[ "$no_comment" == *:* ]]; then
              push_subkey="$(strip_quotes "$(trim "${no_comment%%:*}")")"
              sub_rhs="$(trim "${no_comment#*:}")"
              case "$push_subkey" in
                branches)
                  push_has_branches=1
                  if [[ "$sub_rhs" =~ ^\[(.*)\]$ ]]; then
                    inner="${BASH_REMATCH[1]}"
                    IFS=',' read -r -a items <<< "$inner"
                    for item in "${items[@]}"; do
                      item="$(strip_quotes "$(trim "$item")")"
                      [ -n "$item" ] || continue
                      if [ "$item" = "!main" ]; then
                        push_branches_ignore_main=1
                      elif pattern_matches_main "$item"; then
                        push_branches_match_main=1
                      fi
                    done
                  fi
                  ;;
                branches-ignore)
                  if [[ "$sub_rhs" =~ ^\[(.*)\]$ ]]; then
                    inner="${BASH_REMATCH[1]}"
                    IFS=',' read -r -a items <<< "$inner"
                    for item in "${items[@]}"; do
                      item="$(strip_quotes "$(trim "$item")")"
                      [ -n "$item" ] || continue
                      if pattern_matches_main "$item"; then
                        push_branches_ignore_main=1
                      fi
                    done
                  fi
                  ;;
                tags|tags-ignore)
                  push_has_tags=1
                  ;;
              esac
            fi
          elif [ "$indent" -gt "$push_sub_indent" ]; then
            if [[ "$no_comment" =~ ^-[[:space:]]*(.+)$ ]]; then
              item="$(strip_quotes "$(trim "${BASH_REMATCH[1]}")")"
              if [ "$push_subkey" = "branches" ]; then
                if [ "$item" = "!main" ]; then
                  push_branches_ignore_main=1
                elif pattern_matches_main "$item"; then
                  push_branches_match_main=1
                fi
              elif [ "$push_subkey" = "branches-ignore" ]; then
                if pattern_matches_main "$item"; then
                  push_branches_ignore_main=1
                fi
              fi
            fi
          fi
        fi

        if [[ "$no_comment" =~ :[[:space:]]*[\|\>][+-]?[0-9]*$ ]]; then
          in_block_scalar=1
          block_scalar_indent="$indent"
        fi
        continue
      fi
    fi

    if [ "$in_concurrency" -eq 1 ]; then
      if [ "$indent" -le "$concurrency_indent" ]; then
        in_concurrency=0
        concurrency_indent=-1
      else
        if [[ "$no_comment" =~ ^cancel-in-progress:[[:space:]]*(.*)$ ]]; then
          val="$(strip_quotes "$(trim "${BASH_REMATCH[1]}")")"
          val_lc="${val,,}"
          if [ "$val_lc" = "true" ]; then
            unconditional_cancel=1
          fi
        elif [ "$concurrency_indent" -eq 0 ] && [[ "$no_comment" =~ ^group:[[:space:]]*(.*)$ ]]; then
          val="$(trim "${BASH_REMATCH[1]}")"
          has_top_level_group=1
          if [ -z "$val" ] || [[ "$val" =~ ^[\|\>][+-]?[0-9]*$ ]]; then
            top_level_group=""
          else
            top_level_group="$(strip_quotes "$val")"
          fi
          in_top_group_block=1
          top_group_block_indent="$indent"
          continue
        fi
        if [[ "$no_comment" =~ :[[:space:]]*[\|\>][+-]?[0-9]*$ ]]; then
          in_block_scalar=1
          block_scalar_indent="$indent"
        fi
        continue
      fi
    fi

    # Match top-level `on:` at column 0.
    if [ "$indent" -eq 0 ] && [[ "$no_comment" =~ ^[\'\"]?on[\'\"]?:[[:space:]]*(.*)$ ]]; then
      rhs="$(trim "${BASH_REMATCH[1]}")"
      if [ -z "$rhs" ]; then
        in_on=1
        on_indent=-1
      elif [[ "$rhs" =~ ^\[(.*)\]$ ]]; then
        inner="${BASH_REMATCH[1]}"
        IFS=',' read -r -a items <<< "$inner"
        for item in "${items[@]}"; do
          item="$(strip_quotes "$(trim "$item")")"
          if [ "$item" = "push" ]; then
            triggers_push_main=1
          elif [ "$item" = "schedule" ]; then
            triggers_schedule=1
          elif [ "$item" = "workflow_run" ]; then
            triggers_workflow_run=1
          fi
        done
      else
        item="$(strip_quotes "$rhs")"
        if [ "$item" = "push" ]; then
          triggers_push_main=1
        elif [ "$item" = "schedule" ]; then
          triggers_schedule=1
        elif [ "$item" = "workflow_run" ]; then
          triggers_workflow_run=1
        fi
      fi
      continue
    fi

    # Match top-level or job-level `concurrency:` block.
    if [[ "$no_comment" =~ ^concurrency:[[:space:]]*(.*)$ ]]; then
      rhs="$(trim "${BASH_REMATCH[1]}")"
      if [ -z "$rhs" ]; then
        in_concurrency=1
        concurrency_indent="$indent"
      elif [[ "$rhs" =~ ^\{(.*)\}$ ]]; then
        inner="$(trim "${BASH_REMATCH[1]}")"
        if [ -n "$inner" ]; then
          if [ "$indent" -eq 0 ]; then
            parse_inline_concurrency "$inner" 1
          else
            parse_inline_concurrency "$inner" 0
          fi
        fi
      elif [ "$indent" -eq 0 ]; then
        has_top_level_group=1
        if [[ "$rhs" =~ ^[\|\>][+-]?[0-9]*$ ]]; then
          top_level_group=""
        else
          top_level_group="$(strip_quotes "$rhs")"
        fi
        in_top_group_block=1
        top_group_block_indent=0
      fi
      continue
    fi

    if [[ "$no_comment" =~ :[[:space:]]*[\|\>][+-]?[0-9]*$ ]]; then
      in_block_scalar=1
      block_scalar_indent="$indent"
    fi
  done < "$file"

  finalize_push

  if [ "$unconditional_cancel" -eq 1 ] && { [ "$triggers_push_main" -eq 1 ] || [ "$triggers_schedule" -eq 1 ] || [ "$triggers_workflow_run" -eq 1 ]; }; then
    reason_list=()
    if [ "$triggers_push_main" -eq 1 ]; then
      reason_list+=("push to main")
    fi
    if [ "$triggers_schedule" -eq 1 ]; then
      reason_list+=("schedule")
    fi
    if [ "$triggers_workflow_run" -eq 1 ]; then
      reason_list+=("workflow_run")
    fi
    if [ "${#reason_list[@]}" -eq 1 ]; then
      reasons="${reason_list[0]}"
    elif [ "${#reason_list[@]}" -eq 2 ]; then
      reasons="${reason_list[0]} and ${reason_list[1]}"
    else
      reasons="${reason_list[0]}, ${reason_list[1]}, and ${reason_list[2]}"
    fi
    printf "::error file=%s::Workflow triggers on %s and sets unconditional 'cancel-in-progress: true'. Restrict cancellation to pull requests (e.g. \"cancel-in-progress: \${{ github.event_name == 'pull_request' }}\") or set 'cancel-in-progress: false'.\n" "$rel" "$reasons"
    file_fail=1
  fi

  if [ "$triggers_workflow_run" -eq 1 ] && [ "$has_top_level_group" -eq 1 ]; then
    if ! workflow_run_group_is_safe "$top_level_group"; then
      printf "::error file=%s::Workflow triggers on workflow_run and uses an unfiltered shared top-level concurrency.group ('%s'). Isolate non-matching workflow_run completions into a unique per-run group (e.g. using github.event.workflow_run.conclusion and github.run_id) so failed, cancelled, non-push, or fork-PR runs cannot evict queued runs.\n" "$rel" "$top_level_group"
      file_fail=1
    fi
  fi

  if [ "$file_fail" -ne 0 ]; then
    fail=1
  fi
  checked=$((checked + 1))
}

for file in "${files[@]}"; do
  check_file "$file"
done

if [ "$fail" -ne 0 ]; then
  exit 1
fi

echo "workflow concurrency check passed ✓"
echo "  - checked ${checked} workflows: push-to-main, schedule, and workflow_run concurrency guardrails satisfied"
