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

for file in "${files[@]}"; do
  rel="${file#"$ROOT"/}"
  count_file="$(mktemp)"
  if ! awk -v rel="$rel" -v max="$MAX_TIMEOUT_MINUTES" -v count_file="$count_file" '
    function finish_job() {
      if (current_job != "" && !has_timeout) {
        printf "::error file=%s::Job '\''%s'\'' is missing '\''timeout-minutes'\''. Set a positive integer between 1 and %s.\n", rel, current_job, max
        file_fail = 1
      }
    }
    BEGIN { in_jobs = 0; jobs = 0; file_fail = 0; current_job = ""; has_timeout = 0 }
    {
      sub(/\r$/, "")
      line = $0
      stripped = line
      sub(/^[[:space:]]+/, "", stripped)
      sub(/[[:space:]]+$/, "", stripped)
      if (stripped == "" || stripped ~ /^#/) next
      if (line ~ /^jobs:[[:space:]]*(#.*)?$/) {
        in_jobs = 1
        next
      }
      if (!in_jobs) next
      if (line ~ /^[^[:space:]#]/) {
        finish_job()
        in_jobs = 0
        current_job = ""
        has_timeout = 0
        next
      }
      if (line ~ /^  [A-Za-z0-9_-]+:/) {
        finish_job()
        current_job = stripped
        sub(/:.*/, "", current_job)
        has_timeout = 0
        jobs++
        next
      }
      if (current_job != "" && line ~ /^    timeout-minutes:/) {
        has_timeout = 1
        val = stripped
        sub(/^timeout-minutes:[[:space:]]*/, "", val)
        sub(/[[:space:]]+#.*$/, "", val)
        sub(/[[:space:]]+$/, "", val)
        if (val == "") {
          printf "::error file=%s::Job '\''%s'\'' has an empty '\''timeout-minutes'\'' value. Set a positive integer between 1 and %s.\n", rel, current_job, max
          file_fail = 1
        } else if (val !~ /^[1-9][0-9]*$/) {
          printf "::error file=%s::Job '\''%s'\'' has invalid '\''timeout-minutes: %s'\''. Must be a positive integer between 1 and %s.\n", rel, current_job, val, max
          file_fail = 1
        } else if (val + 0 > max) {
          printf "::error file=%s::Job '\''%s'\'' sets '\''timeout-minutes: %s'\'', which exceeds the %s-minute ceiling.\n", rel, current_job, val, max
          file_fail = 1
        }
      }
    }
    END {
      finish_job()
      if (jobs == 0) {
        printf "::error file=%s::No jobs found under top-level '\''jobs:'\'' block.\n", rel
        file_fail = 1
      }
      print jobs > count_file
      exit file_fail
    }
  ' "$file"; then
    fail=1
  fi
  checked_jobs=$((checked_jobs + $(cat "$count_file")))
  rm -f "$count_file"
  checked_files=$((checked_files + 1))
done

if [ "$fail" -ne 0 ]; then
  exit 1
fi

echo "workflow timeouts check passed ✓"
echo "  - all ${checked_jobs} jobs across ${checked_files} workflows declare explicit timeout-minutes (1-${MAX_TIMEOUT_MINUTES}m)"
