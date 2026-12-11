#!/usr/bin/env bash
#
# Guards repository Dockerfiles against mutable external image references.
#
# Every external image reference in `FROM`, `COPY --from=`, and `RUN --mount=...,from=` must pin
# to a human-readable tag followed by a full 64-character lowercase hexadecimal SHA256 digest (e.g.
# `mcr.microsoft.com/dotnet/aspnet:11.0@sha256:<64-hex>`).
# `FROM scratch`, references to earlier `AS <stage>` aliases in the same Dockerfile, and earlier
# 0-based numeric stage indices (for `COPY --from=` and `RUN --mount=...,from=`) are allowed
# without a digest.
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
checked_refs=0

strip_quotes() {
  local val="$1"
  if [[ "${#val}" -ge 2 ]]; then
    if [[ "$val" == \"*\" || "$val" == \'*\' ]]; then
      val="${val:1:${#val}-2}"
    fi
  fi
  printf '%s' "$val"
}

validate_external_image_ref() {
  local rel="$1"
  local line_no="$2"
  local context="$3"
  local image_ref="$4"
  local name_part last_component

  checked_refs=$((checked_refs + 1))

  if [[ ! "$image_ref" =~ ^[^[:space:]@]+@sha256:[0-9a-f]{64}$ ]]; then
    echo "::error file=${rel},line=${line_no}::Unpinned external image '${image_ref}' in ${context}. Pin to a tag and 64-character lowercase SHA256 digest: image:tag@sha256:<64-hex>"
    return 1
  fi

  name_part="${image_ref%@sha256:*}"
  last_component="${name_part##*/}"
  if [[ ! "$last_component" =~ ^[^:]+:[A-Za-z0-9_][A-Za-z0-9._-]{0,127}$ ]]; then
    echo "::error file=${rel},line=${line_no}::Pinned external image '${image_ref}' in ${context} is missing a human-readable tag before @sha256:. Expected format: image:tag@sha256:<64-hex>"
    return 1
  fi

  return 0
}

check_file() {
  local file="$1"
  local rel="${file#"$ROOT"/}"
  local file_fail=0
  local line_no=0
  local start_line=0
  local stage_count=0
  local line stripped cont_stripped instr stmt rest
  local image_ref image_lower alias_name
  local token token_lower from_ref from_lower mount_spec field key val val_lower
  local -A stage_aliases=()
  local -a tokens=()
  local -a mount_fields=()
  local idx=0

  while IFS= read -r line || [[ -n "$line" ]]; do
    line_no=$((line_no + 1))
    # Strip trailing CR for CRLF safety.
    line="${line%$'\r'}"

    stripped="${line#"${line%%[![:space:]]*}"}"
    stripped="${stripped%"${stripped##*[![:space:]]}"}"
    if [[ -z "$stripped" || "$stripped" == \#* ]]; then
      continue
    fi

    if [[ ! "$stripped" =~ ^([Ff][Rr][Oo][Mm]|[Cc][Oo][Pp][Yy]|[Rr][Uu][Nn])[[:space:]]+(.*)$ ]]; then
      continue
    fi

    start_line="$line_no"
    instr="${BASH_REMATCH[1]^^}"
    stmt="${BASH_REMATCH[2]}"

    # Join line continuations if the instruction spans multiple lines.
    while [[ "$stmt" == *\\ ]]; do
      stmt="${stmt%\\}"
      while IFS= read -r line || [[ -n "$line" ]]; do
        line_no=$((line_no + 1))
        line="${line%$'\r'}"
        cont_stripped="${line#"${line%%[![:space:]]*}"}"
        if [[ -z "$cont_stripped" || "$cont_stripped" == \#* ]]; then
          continue
        fi
        stmt="${stmt} ${line}"
        break
      done
    done

    rest="${stmt#"${stmt%%[![:space:]]*}"}"
    rest="${rest%"${rest##*[![:space:]]}"}"

    read -r -a tokens <<< "$rest"

    case "$instr" in
      FROM)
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

        # Validate against scratch and earlier stage aliases before registering this stage's alias.
        if [[ "$image_lower" != "scratch" && -z "${stage_aliases[$image_lower]+x}" ]]; then
          if ! validate_external_image_ref "$rel" "$start_line" "FROM" "$image_ref"; then
            file_fail=1
          fi
        fi

        if [[ $((idx + 2)) -lt "${#tokens[@]}" ]]; then
          token="${tokens[$((idx + 1))]}"
          if [[ "${token,,}" == "as" ]]; then
            alias_name="${tokens[$((idx + 2))]}"
            stage_aliases["${alias_name,,}"]=1
          fi
        fi

        stage_count=$((stage_count + 1))
        ;;

      COPY)
        idx=0
        while [[ "$idx" -lt "${#tokens[@]}" && "${tokens[$idx]}" == --* ]]; do
          token="${tokens[$idx]}"
          idx=$((idx + 1))
          if [[ "$token" == "--" ]]; then
            break
          fi

          token_lower="${token,,}"
          if [[ "$token_lower" != --from=* ]]; then
            continue
          fi

          from_ref="$(strip_quotes "${token#*=}")"
          if [[ -z "$from_ref" ]]; then
            echo "::error file=${rel},line=${start_line}::Malformed COPY instruction with empty --from= reference"
            file_fail=1
            continue
          fi

          from_lower="${from_ref,,}"
          if [[ -n "${stage_aliases[$from_lower]+x}" ]]; then
            continue
          fi
          if [[ "$from_ref" =~ ^[0-9]+$ ]] && (( stage_count > 1 && 10#$from_ref < stage_count - 1 )); then
            continue
          fi

          if ! validate_external_image_ref "$rel" "$start_line" "COPY --from" "$from_ref"; then
            file_fail=1
          fi
        done
        ;;

      RUN)
        idx=0
        while [[ "$idx" -lt "${#tokens[@]}" && "${tokens[$idx]}" == --* ]]; do
          token="${tokens[$idx]}"
          idx=$((idx + 1))
          if [[ "$token" == "--" ]]; then
            break
          fi

          token_lower="${token,,}"
          if [[ "$token_lower" != --mount=* ]]; then
            continue
          fi

          mount_spec="$(strip_quotes "${token#*=}")"
          IFS=',' read -r -a mount_fields <<< "$mount_spec"
          for field in "${mount_fields[@]}"; do
            if [[ "$field" != *=* ]]; then
              continue
            fi
            key="${field%%=*}"
            if [[ "${key,,}" != "from" ]]; then
              continue
            fi

            val="$(strip_quotes "${field#*=}")"
            if [[ -z "$val" ]]; then
              echo "::error file=${rel},line=${start_line}::Malformed RUN --mount instruction with empty from= reference"
              file_fail=1
              continue
            fi

            val_lower="${val,,}"
            if [[ -n "${stage_aliases[$val_lower]+x}" ]]; then
              continue
            fi
            if [[ "$val" =~ ^[0-9]+$ ]] && (( stage_count > 1 && 10#$val < stage_count - 1 )); then
              continue
            fi

            if ! validate_external_image_ref "$rel" "$start_line" "RUN --mount" "$val"; then
              file_fail=1
            fi
          done
        done
        ;;
    esac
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
echo "  - all ${checked_refs} external image references across ${checked_files} Dockerfiles are pinned to tag@sha256 digests"
