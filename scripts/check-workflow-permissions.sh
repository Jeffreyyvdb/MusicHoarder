#!/usr/bin/env bash
#
# Guards GitHub Actions workflows against missing or overly broad top-level permissions.
#
# Every workflow under .github/workflows/ must declare an explicit top-level `permissions:` block
# restricted to empty (`{}`) or read-only scopes (e.g. `contents: read`). Write permissions belong
# on the specific jobs that need them, never at the workflow top level.
#
# Usage:
#   bash scripts/check-workflow-permissions.sh [workflows-dir]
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

check_file() {
  local file="$1"
  local rel="${file#"$ROOT"/}"
  local found=0
  local in_perms=0
  local has_entries=0
  local file_fail=0
  local line stripped rhs inner entry key val

  while IFS= read -r line || [ -n "$line" ]; do
    # Strip trailing CR for CRLF safety.
    line="${line%$'\r'}"

    # Skip blank lines and full-line comments.
    stripped="$(trim "$line")"
    if [ -z "$stripped" ] || [[ "$stripped" == \#* ]]; then
      continue
    fi

    if [ "$in_perms" -eq 1 ]; then
      # Indented line belongs to the top-level permissions mapping.
      if [[ "$line" =~ ^[[:space:]]+ ]]; then
        has_entries=1
        # Strip inline comment.
        entry="$(trim "${stripped%%#*}")"
        if [[ "$entry" != *:* ]]; then
          echo "::error file=${rel}::Unparseable top-level permission entry: '${entry}'"
          file_fail=1
          continue
        fi
        key="$(trim "${entry%%:*}")"
        val="$(trim "${entry#*:}")"
        val="${val%\"}"; val="${val#\"}"
        val="${val%\'}"; val="${val#\'}"
        if [ "$val" != "read" ] && [ "$val" != "none" ]; then
          echo "::error file=${rel}::Top-level permission '${key}: ${val}' is not read-only. Scope write permissions to the specific job that needs them."
          file_fail=1
        fi
        continue
      else
        # Reached the next top-level YAML key.
        if [ "$has_entries" -eq 0 ]; then
          echo "::error file=${rel}::Top-level 'permissions:' block is empty. Use 'permissions: {}' or 'contents: read'."
          file_fail=1
        fi
        in_perms=0
      fi
    fi

    # Match top-level `permissions:` at column 0.
    if [[ "$line" =~ ^permissions:[[:space:]]*(.*)$ ]]; then
      found=1
      rhs="${BASH_REMATCH[1]}"
      # Strip inline comment and trim whitespace.
      rhs="$(trim "${rhs%%#*}")"
      if [ -z "$rhs" ]; then
        in_perms=1
        has_entries=0
      elif [ "$rhs" = "{}" ]; then
        in_perms=0
      elif [[ "$rhs" =~ ^\{(.*)\}$ ]]; then
        inner="$(trim "${BASH_REMATCH[1]}")"
        if [ -n "$inner" ]; then
          IFS=',' read -r -a pairs <<< "$inner"
          for entry in "${pairs[@]}"; do
            entry="$(trim "$entry")"
            [ -n "$entry" ] || continue
            key="$(trim "${entry%%:*}")"
            val="$(trim "${entry#*:}")"
            val="${val%\"}"; val="${val#\"}"
            val="${val%\'}"; val="${val#\'}"
            if [ "$val" != "read" ] && [ "$val" != "none" ]; then
              echo "::error file=${rel}::Top-level permission '${key}: ${val}' is not read-only. Scope write permissions to the specific job that needs them."
              file_fail=1
            fi
          done
        fi
      else
        echo "::error file=${rel}::Top-level 'permissions: ${rhs}' is not allowed. Use 'permissions: {}' or explicit read-only scopes (e.g. 'contents: read')."
        file_fail=1
      fi
    fi
  done < "$file"

  if [ "$in_perms" -eq 1 ] && [ "$has_entries" -eq 0 ]; then
    echo "::error file=${rel}::Top-level 'permissions:' block is empty. Use 'permissions: {}' or 'contents: read'."
    file_fail=1
  fi

  if [ "$found" -eq 0 ]; then
    echo "::error file=${rel}::Missing top-level 'permissions:' block. Add 'permissions: {}' or 'permissions: { contents: read }'."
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

echo "workflow permissions check passed ✓"
echo "  - all ${checked} workflows declare explicit empty or read-only top-level permissions"
