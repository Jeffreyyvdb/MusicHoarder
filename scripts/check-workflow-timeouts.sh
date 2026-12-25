#!/usr/bin/env bash
#
# Guards GitHub Actions workflows against missing, invalid, or excessive job timeouts.
#
# Every job under .github/workflows/ must declare an explicit `timeout-minutes` value that is
# a positive integer no greater than 60 minutes. Unbounded jobs inherit GitHub's 360-minute
# platform default, which can waste runner minutes or wedge serialized concurrency queues.
#
# Usage:
#   bash scripts/check-workflow-timeouts.sh [workflows-dir]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WORKFLOWS_DIR="${1:-$ROOT/.github/workflows}"
MAX_TIMEOUT_MINUTES=60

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
checked_files=0
checked_jobs=0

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

check_file() {
  local file="$1"
  local rel="${file#"$ROOT"/}"
  local in_jobs=0
  local job_indent=-1
  local prop_indent=-1
  local current_job=""
  local job_has_timeout=0
  local in_block_scalar=0
  local block_scalar_indent=-1
  local file_jobs=0
  local file_fail=0
  local line stripped indent entry no_comment val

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

    if [ "$in_block_scalar" -eq 1 ]; then
      if [ "$indent" -gt "$block_scalar_indent" ]; then
        continue
      fi
      in_block_scalar=0
      block_scalar_indent=-1
    fi

    if [ "$in_jobs" -eq 1 ]; then
      if [ "$indent" -eq 0 ]; then
        if [ -n "$current_job" ] && [ "$job_has_timeout" -eq 0 ]; then
          echo "::error file=${rel}::Job '${current_job}' is missing 'timeout-minutes'. Set a positive integer between 1 and ${MAX_TIMEOUT_MINUTES}."
          file_fail=1
        fi
        in_jobs=0
        current_job=""
        job_indent=-1
        prop_indent=-1
        job_has_timeout=0
      else
        if [ "$job_indent" -eq -1 ]; then
          job_indent="$indent"
        fi

        if [ "$indent" -eq "$job_indent" ]; then
          if [ -n "$current_job" ] && [ "$job_has_timeout" -eq 0 ]; then
            echo "::error file=${rel}::Job '${current_job}' is missing 'timeout-minutes'. Set a positive integer between 1 and ${MAX_TIMEOUT_MINUTES}."
            file_fail=1
          fi
          trim_into entry "${stripped%%#*}"
          current_job="$(trim "${entry%%:*}")"
          job_has_timeout=0
          prop_indent=-1
          file_jobs=$((file_jobs + 1))
          checked_jobs=$((checked_jobs + 1))
          continue
        fi

        if [ "$indent" -gt "$job_indent" ]; then
          if [ "$prop_indent" -eq -1 ]; then
            prop_indent="$indent"
          fi

          if [ "$indent" -eq "$prop_indent" ]; then
            trim_into no_comment "${stripped%%#*}"
            if [[ "$no_comment" =~ :[[:space:]]*[\|\>][+-]?[0-9]*$ ]]; then
              in_block_scalar=1
              block_scalar_indent="$indent"
            fi

            if [[ "$stripped" =~ ^timeout-minutes:[[:space:]]*(.*)$ ]]; then
              job_has_timeout=1
              val="$(trim "${BASH_REMATCH[1]%%#*}")"
              if [ -z "$val" ]; then
                echo "::error file=${rel}::Job '${current_job}' has an empty 'timeout-minutes' value. Set a positive integer between 1 and ${MAX_TIMEOUT_MINUTES}."
                file_fail=1
              elif ! [[ "$val" =~ ^[1-9][0-9]*$ ]]; then
                echo "::error file=${rel}::Job '${current_job}' has invalid 'timeout-minutes: ${val}'. Must be a positive integer between 1 and ${MAX_TIMEOUT_MINUTES}."
                file_fail=1
              elif [ "$val" -gt "$MAX_TIMEOUT_MINUTES" ]; then
                echo "::error file=${rel}::Job '${current_job}' sets 'timeout-minutes: ${val}', which exceeds the ${MAX_TIMEOUT_MINUTES}-minute ceiling."
                file_fail=1
              fi
            fi
          fi
        fi
        continue
      fi
    fi

    # Match top-level `jobs:` at column 0.
    if [[ "$line" =~ ^jobs:[[:space:]]*(#.*)?$ ]]; then
      in_jobs=1
      job_indent=-1
      prop_indent=-1
      current_job=""
      job_has_timeout=0
    fi
  done < "$file"

  if [ -n "$current_job" ] && [ "$job_has_timeout" -eq 0 ]; then
    echo "::error file=${rel}::Job '${current_job}' is missing 'timeout-minutes'. Set a positive integer between 1 and ${MAX_TIMEOUT_MINUTES}."
    file_fail=1
  fi

  if [ "$file_jobs" -eq 0 ]; then
    echo "::error file=${rel}::No jobs found under top-level 'jobs:' block."
    file_fail=1
  fi

  if [ "$file_fail" -ne 0 ]; then
    fail=1
  fi
  checked_files=$((checked_files + 1))
}

for file in "${files[@]}"; do
  check_file "$file"
done

if [ "$fail" -ne 0 ]; then
  exit 1
fi

echo "workflow timeouts check passed ✓"
echo "  - all ${checked_jobs} jobs across ${checked_files} workflows declare explicit timeout-minutes (1-${MAX_TIMEOUT_MINUTES}m)"
