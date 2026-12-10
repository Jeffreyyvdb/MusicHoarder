#!/usr/bin/env bash
#
# Guards GitHub Actions workflows and composite actions against mutable external action references.
#
# Every external `uses:` directive under .github/workflows/ and .github/actions/ must pin to a
# full 40-character lowercase hexadecimal commit SHA followed by an inline `# v...` version
# comment (e.g. `actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1`).
# Local relative actions starting with `./` are allowed without a SHA.
#
# Usage:
#   bash scripts/check-action-pinning.sh [workflows-dir] [actions-dir]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WORKFLOWS_DIR="${1:-$ROOT/.github/workflows}"
ACTIONS_DIR="${2:-$ROOT/.github/actions}"

if [[ ! -d "$WORKFLOWS_DIR" ]]; then
  echo "::error::Workflows directory not found: $WORKFLOWS_DIR"
  exit 1
fi

if [[ "$#" -ge 2 && ! -d "$ACTIONS_DIR" ]]; then
  echo "::error::Actions directory not found: $ACTIONS_DIR"
  exit 1
fi

shopt -s nullglob
files=("$WORKFLOWS_DIR"/*.yml "$WORKFLOWS_DIR"/*.yaml)
if [[ -d "$ACTIONS_DIR" ]]; then
  files+=("$ACTIONS_DIR"/*/action.yml "$ACTIONS_DIR"/*/action.yaml)
fi
shopt -u nullglob

if [[ "${#files[@]}" -eq 0 ]]; then
  echo "::error::No workflow or action files found in $WORKFLOWS_DIR"
  exit 1
fi

fail=0
checked_files=0
checked_uses=0

check_file() {
  local file="$1"
  local rel="${file#"$ROOT"/}"
  local file_fail=0
  local line_no=0
  local in_block_scalar=0
  local block_indent=0
  local line stripped prefix indent rhs ref comment
  local block_scalar_re='^[[:space:]]*(-[[:space:]]+)?[A-Za-z0-9_.-]+:[[:space:]]*[|>][+-]?[0-9]*([[:space:]]+#.*)?$'

  while IFS= read -r line || [[ -n "$line" ]]; do
    line_no=$((line_no + 1))
    # Strip trailing CR for CRLF safety.
    line="${line%$'\r'}"

    stripped="${line#"${line%%[![:space:]]*}"}"
    stripped="${stripped%"${stripped##*[![:space:]]}"}"
    if [[ -z "$stripped" ]]; then
      continue
    fi

    prefix="${line%%[^ ]*}"
    indent="${#prefix}"
    if [[ "$in_block_scalar" -eq 1 ]]; then
      if [[ "$indent" -gt "$block_indent" ]]; then
        continue
      fi
      in_block_scalar=0
    fi

    # Skip full-line comments.
    if [[ "$stripped" == \#* ]]; then
      continue
    fi

    # Detect YAML block scalars (e.g. `run: |`, `script: >-`) so `uses:` text inside scripts is ignored.
    if [[ "$line" =~ $block_scalar_re ]]; then
      in_block_scalar=1
      block_indent="$indent"
      continue
    fi

    if [[ "$line" =~ ^[[:space:]]*(-[[:space:]]+)?uses:[[:space:]]*(.*)$ ]]; then
      rhs="${BASH_REMATCH[2]}"
      if [[ "$rhs" == *#* ]]; then
        ref="${rhs%%#*}"
        comment="${rhs#*#}"
      else
        ref="$rhs"
        comment=""
      fi

      ref="${ref#"${ref%%[![:space:]]*}"}"
      ref="${ref%"${ref##*[![:space:]]}"}"
      comment="${comment#"${comment%%[![:space:]]*}"}"
      comment="${comment%"${comment##*[![:space:]]}"}"

      # Strip matching surrounding quotes around the action reference if present.
      if [[ "$ref" == \"*\" && ${#ref} -ge 2 ]]; then
        ref="${ref#\"}"
        ref="${ref%\"}"
      elif [[ "$ref" == \'*\' && ${#ref} -ge 2 ]]; then
        ref="${ref#\'}"
        ref="${ref%\'}"
      fi

      # Local relative actions (e.g. `./.github/actions/setup-bun-cached`) do not need a SHA.
      if [[ "$ref" == ./* ]]; then
        continue
      fi

      checked_uses=$((checked_uses + 1))

      if [[ ! "$ref" =~ ^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+(/[A-Za-z0-9_./-]+)?@[0-9a-f]{40}$ ]]; then
        echo "::error file=${rel},line=${line_no}::Unpinned external action '${ref}'. Pin to a 40-character lowercase commit SHA with a version comment: owner/repo@<40-hex-sha> # vX.Y.Z"
        file_fail=1
        continue
      fi

      if [[ -z "$comment" || ! "$comment" =~ ^v[0-9]+(\.[0-9]+)*([._-][0-9A-Za-z._-]+)?([[:space:]]|$) ]]; then
        echo "::error file=${rel},line=${line_no}::Pinned action '${ref}' is missing a trailing version comment. Expected format: owner/repo@<40-hex-sha> # vX.Y.Z"
        file_fail=1
      fi
    fi
  done < "$file"

  if [[ "$file_fail" -ne 0 ]]; then
    fail=1
  fi
  checked_files=$((checked_files + 1))
}

for file in "${files[@]}"; do
  check_file "$file"
done

if [[ "$fail" -ne 0 ]]; then
  exit 1
fi

echo "action pinning check passed ✓"
echo "  - all ${checked_uses} external uses across ${checked_files} workflow/action files are pinned to 40-char commit SHAs with version comments"
