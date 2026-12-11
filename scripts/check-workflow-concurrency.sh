#!/usr/bin/env bash
#
# Guards GitHub Actions workflows against unconditional `cancel-in-progress: true` on workflows
# triggered by `push` to `main` or `schedule`.
#
# Rapid merges to `main` or overlapping scheduled runs should let active runs finish so shared
# caches (NuGet, Bun, pip, Gradle, Buildx) stay warm and CodeQL SARIF uploads complete, while
# superseded `pull_request` runs can still cancel via:
#   cancel-in-progress: ${{ github.event_name == 'pull_request' }}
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

trim() {
  local s="$1"
  s="${s#"${s%%[![:space:]]*}"}"
  s="${s%"${s##*[![:space:]]}"}"
  printf '%s' "$s"
}

leading_spaces() {
  local s="$1"
  local rest="${s#"${s%%[^ ]*}"}"
  printf '%d' $(( ${#s} - ${#rest} ))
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
  local in_concurrency=0
  local concurrency_indent=-1
  local unconditional_cancel=0
  local in_block_scalar=0
  local block_scalar_indent=-1
  local file_fail=0
  local line stripped indent no_comment rhs inner entry key val val_lc item sub_rhs reasons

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
    stripped="$(trim "$line")"
    if [ -z "$stripped" ] || [[ "$stripped" == \#* ]]; then
      continue
    fi

    indent="$(leading_spaces "$line")"

    if [ "$in_block_scalar" -eq 1 ]; then
      if [ "$indent" -gt "$block_scalar_indent" ]; then
        continue
      fi
      in_block_scalar=0
      block_scalar_indent=-1
    fi

    no_comment="$(trim "${stripped%%#*}")"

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
            elif [ "$key" = "push" ]; then
              in_push=1
              push_sub_indent=-1
              push_subkey=""
              push_has_branches=0
              push_branches_match_main=0
              push_branches_ignore_main=0
              push_has_tags=0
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
          fi
        done
      else
        item="$(strip_quotes "$rhs")"
        if [ "$item" = "push" ]; then
          triggers_push_main=1
        elif [ "$item" = "schedule" ]; then
          triggers_schedule=1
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
          IFS=',' read -r -a pairs <<< "$inner"
          for entry in "${pairs[@]}"; do
            entry="$(trim "$entry")"
            [ -n "$entry" ] || continue
            [[ "$entry" == *:* ]] || continue
            key="$(strip_quotes "$(trim "${entry%%:*}")")"
            val="$(strip_quotes "$(trim "${entry#*:}")")"
            val_lc="${val,,}"
            if [ "$key" = "cancel-in-progress" ] && [ "$val_lc" = "true" ]; then
              unconditional_cancel=1
            fi
          done
        fi
      fi
      continue
    fi

    if [[ "$no_comment" =~ :[[:space:]]*[\|\>][+-]?[0-9]*$ ]]; then
      in_block_scalar=1
      block_scalar_indent="$indent"
    fi
  done < "$file"

  finalize_push

  if [ "$unconditional_cancel" -eq 1 ] && { [ "$triggers_push_main" -eq 1 ] || [ "$triggers_schedule" -eq 1 ]; }; then
    if [ "$triggers_push_main" -eq 1 ] && [ "$triggers_schedule" -eq 1 ]; then
      reasons="push to main and schedule"
    elif [ "$triggers_push_main" -eq 1 ]; then
      reasons="push to main"
    else
      reasons="schedule"
    fi
    printf "::error file=%s::Workflow triggers on %s and sets unconditional 'cancel-in-progress: true'. Restrict cancellation to pull requests (e.g. \"cancel-in-progress: \${{ github.event_name == 'pull_request' }}\") or set 'cancel-in-progress: false'.\n" "$rel" "$reasons"
    file_fail=1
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
echo "  - checked ${checked} workflows: none set unconditional cancel-in-progress: true on push-to-main or schedule triggers"
