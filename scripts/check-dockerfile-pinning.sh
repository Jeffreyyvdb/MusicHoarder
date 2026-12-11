#!/usr/bin/env bash
#
# Guards repository Dockerfiles against mutable external base image references.
#
# Every external `FROM` instruction must pin to a human-readable tag followed by a full
# 64-character lowercase hexadecimal SHA256 digest (e.g.
# `mcr.microsoft.com/dotnet/aspnet:11.0@sha256:<64-hex>`).
# `FROM scratch` and references to earlier `AS <stage>` aliases in the same Dockerfile are
# allowed without a digest, and optional `--platform=...` flags before the image are supported.
#
# Usage:
#   bash scripts/check-dockerfile-pinning.sh [dockerfile-or-dir ...]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

collect_from_dir() {
  local dir="$1"
  local found_file
  while IFS= read -r -d '' found_file; do
    files+=("$found_file")
  done < <(
    find "$dir" \
      \( -name .git -o -name node_modules -o -name bin -o -name obj -o -name .svelte-kit -o -name .venv -o -name venv \) -prune \
      -o -type f \( -name 'Dockerfile' -o -name 'Dockerfile.*' -o -name '*.Dockerfile' \) ! -name '*.dockerignore' -print0 \
      | sort -z
  )
}

files=()
if [[ "$#" -eq 0 ]]; then
  collect_from_dir "$ROOT"
else
  for target in "$@"; do
    if [[ -d "$target" ]]; then
      collect_from_dir "$target"
    elif [[ -f "$target" ]]; then
      files+=("$target")
    else
      echo "::error::Dockerfile or directory not found: $target"
      exit 1
    fi
  done
fi

if [[ "${#files[@]}" -eq 0 ]]; then
  echo "::error::No Dockerfiles found to check"
  exit 1
fi

fail=0
checked_files=0
checked_froms=0

check_file() {
  local file="$1"
  local rel="${file#"$ROOT"/}"
  local file_fail=0
  local line_no=0
  local start_line=0
  local line stripped from_stmt rest image_ref image_lower name_part last_component alias_name
  local -A stage_aliases=()
  local -a tokens=()
  local idx=0
  local token

  while IFS= read -r line || [[ -n "$line" ]]; do
    line_no=$((line_no + 1))
    # Strip trailing CR for CRLF safety.
    line="${line%$'\r'}"

    stripped="${line#"${line%%[![:space:]]*}"}"
    stripped="${stripped%"${stripped##*[![:space:]]}"}"
    if [[ -z "$stripped" || "$stripped" == \#* ]]; then
      continue
    fi

    if [[ ! "$stripped" =~ ^[Ff][Rr][Oo][Mm][[:space:]]+(.*)$ ]]; then
      continue
    fi

    start_line="$line_no"
    from_stmt="${BASH_REMATCH[1]}"

    # Join line continuations if the FROM instruction spans multiple lines.
    while [[ "$from_stmt" == *\\ ]]; do
      from_stmt="${from_stmt%\\}"
      if ! IFS= read -r line; then
        break
      fi
      line_no=$((line_no + 1))
      line="${line%$'\r'}"
      from_stmt="${from_stmt} ${line}"
    done

    rest="${from_stmt#"${from_stmt%%[![:space:]]*}"}"
    rest="${rest%"${rest##*[![:space:]]}"}"

    read -r -a tokens <<< "$rest"
    idx=0
    while [[ "$idx" -lt "${#tokens[@]}" && "${tokens[$idx]}" == --* ]]; do
      idx=$((idx + 1))
    done

    if [[ "$idx" -ge "${#tokens[@]}" ]]; then
      echo "::error file=${rel},line=${start_line}::Malformed FROM instruction with no base image reference"
      file_fail=1
      continue
    fi

    image_ref="${tokens[$idx]}"
    image_lower="${image_ref,,}"

    # Record stage alias (`AS <name>`) before validating so later `FROM <alias>` stages are recognized.
    if [[ $((idx + 2)) -lt "${#tokens[@]}" ]]; then
      token="${tokens[$((idx + 1))]}"
      if [[ "${token,,}" == "as" ]]; then
        alias_name="${tokens[$((idx + 2))]}"
        stage_aliases["${alias_name,,}"]=1
      fi
    fi

    if [[ "$image_lower" == "scratch" ]]; then
      continue
    fi

    if [[ -n "${stage_aliases[$image_lower]+x}" ]]; then
      continue
    fi

    checked_froms=$((checked_froms + 1))

    if [[ ! "$image_ref" =~ ^[^[:space:]@]+@sha256:[0-9a-f]{64}$ ]]; then
      echo "::error file=${rel},line=${start_line}::Unpinned external base image '${image_ref}'. Pin to a tag and 64-character lowercase SHA256 digest: image:tag@sha256:<64-hex>"
      file_fail=1
      continue
    fi

    name_part="${image_ref%@sha256:*}"
    last_component="${name_part##*/}"
    if [[ ! "$last_component" =~ ^[^:]+:[A-Za-z0-9_][A-Za-z0-9._-]{0,127}$ ]]; then
      echo "::error file=${rel},line=${start_line}::Pinned external base image '${image_ref}' is missing a human-readable tag before @sha256:. Expected format: image:tag@sha256:<64-hex>"
      file_fail=1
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

echo "Dockerfile pinning check passed ✓"
echo "  - all ${checked_froms} external FROM instructions across ${checked_files} Dockerfiles are pinned to tag@sha256 digests"
