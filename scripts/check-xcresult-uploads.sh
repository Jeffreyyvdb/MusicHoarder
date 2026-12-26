#!/usr/bin/env bash
#
# Guards GitHub Actions workflows against uncompressed or unbounded .xcresult artifact uploads.
#
# Raw .xcresult bundles contain thousands of small files and can stall actions/upload-artifact
# until the job timeout expires. Every actions/upload-artifact step under .github/workflows/
# whose `with.path` references `.xcresult` must:
#   1. Upload a compressed `.xcresult.tar.gz` archive (not a raw `.xcresult` directory).
#   2. Declare an explicit positive integer `timeout-minutes`.
#   3. Declare `continue-on-error: true` so upload failures never hide the underlying test failure.
#
# Usage:
#   bash scripts/check-xcresult-uploads.sh [workflows-dir]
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

# shellcheck source=scripts/lib/yaml-text.sh
# shellcheck disable=SC1091
source "$ROOT/scripts/lib/yaml-text.sh"

fail=0
checked_files=0
checked_uploads=0

is_yaml_true() {
  local unquoted val_lc
  trim "$1"
  strip_quotes "$REPLY"
  trim "$REPLY"
  unquoted="$REPLY"
  val_lc="${unquoted,,}"
  [ "$val_lc" = "true" ]
}

is_positive_int() {
  local val
  trim "$1"
  strip_quotes "$REPLY"
  trim "$REPLY"
  val="$REPLY"
  [[ "$val" =~ ^[1-9][0-9]*$ ]]
}

check_file() {
  local file="$1"
  local rel="${file#"$ROOT"/}"
  local in_jobs=0
  local job_indent=-1
  local job_prop_indent=-1
  local current_job=""
  local in_steps=0
  local step_indent=-1
  local step_key_indent=-1
  local in_step=0
  local in_with=0
  local with_parent_indent=-1
  local in_block_scalar=0
  local block_scalar_indent=-1
  local block_scalar_is_path=0

  local step_name=""
  local step_uses=""
  local step_has_timeout=0
  local step_timeout=""
  local step_has_continue_on_error=0
  local step_continue_on_error=""
  local step_paths=()

  local file_fail=0
  local line stripped indent no_comment after_dash key val step_label

  record_with_entry() {
    local wkey="$1"
    local wval="$2"
    if [ "$wkey" = "path" ] && [ -n "$wval" ]; then
      strip_quotes "$wval"
      trim "$REPLY"
      if [ -n "$REPLY" ]; then
        step_paths+=("$REPLY")
      fi
    fi
  }

  record_step_entry() {
    local skey="$1"
    local sval="$2"
    local sindent="$3"
    local flow_inner flow_entry fkey fval

    case "$skey" in
      name)
        strip_quotes "$sval"
        step_name="$REPLY"
        ;;
      uses)
        strip_quotes "$sval"
        step_uses="$REPLY"
        ;;
      timeout-minutes)
        step_has_timeout=1
        step_timeout="$sval"
        ;;
      continue-on-error)
        step_has_continue_on_error=1
        step_continue_on_error="$sval"
        ;;
      with)
        if [ -z "$sval" ]; then
          in_with=1
          with_parent_indent="$sindent"
        elif [[ "$sval" =~ ^\{(.*)\}$ ]]; then
          trim "${BASH_REMATCH[1]}"
          flow_inner="$REPLY"
          if [ -n "$flow_inner" ]; then
            IFS=',' read -r -a pairs <<< "$flow_inner"
            for flow_entry in "${pairs[@]}"; do
              trim "$flow_entry"
              flow_entry="$REPLY"
              [ -n "$flow_entry" ] || continue
              [[ "$flow_entry" == *:* ]] || continue
              trim "${flow_entry%%:*}"
              strip_quotes "$REPLY"
              fkey="$REPLY"
              trim "${flow_entry#*:}"
              fval="$REPLY"
              record_with_entry "$fkey" "$fval"
            done
          fi
        fi
        ;;
    esac
  }

  finalize_step() {
    local p has_xcresult=0

    if [ "$in_step" -eq 0 ]; then
      return
    fi

    if [[ "$step_uses" == "actions/upload-artifact" || "$step_uses" == actions/upload-artifact@* ]]; then
      for p in "${step_paths[@]}"; do
        if [[ "$p" == *".xcresult"* ]]; then
          has_xcresult=1
          break
        fi
      done

      if [ "$has_xcresult" -eq 1 ]; then
        checked_uploads=$((checked_uploads + 1))

        if [ -n "$step_name" ]; then
          step_label="step '${step_name}'"
        else
          step_label="step '${step_uses}'"
        fi

        for p in "${step_paths[@]}"; do
          if [[ "$p" == *".xcresult"* ]] && [[ ! "$p" =~ \.xcresult\.tar\.gz$ ]]; then
            echo "::error file=${rel}::Job '${current_job}' (${step_label}) uploads uncompressed .xcresult path '${p}'. Compress it to a .xcresult.tar.gz archive first."
            file_fail=1
          fi
        done

        if [ "$step_has_timeout" -eq 0 ]; then
          echo "::error file=${rel}::Job '${current_job}' (${step_label}) uploads an .xcresult artifact without 'timeout-minutes'. Set a positive integer step timeout (e.g. timeout-minutes: 3)."
          file_fail=1
        elif ! is_positive_int "$step_timeout"; then
          echo "::error file=${rel}::Job '${current_job}' (${step_label}) has invalid 'timeout-minutes: ${step_timeout}' on .xcresult upload. Set a positive integer."
          file_fail=1
        fi

        if [ "$step_has_continue_on_error" -eq 0 ] || ! is_yaml_true "$step_continue_on_error"; then
          echo "::error file=${rel}::Job '${current_job}' (${step_label}) uploads an .xcresult artifact without 'continue-on-error: true'."
          file_fail=1
        fi
      fi
    fi

    in_step=0
    in_with=0
    with_parent_indent=-1
    step_key_indent=-1
    step_name=""
    step_uses=""
    step_has_timeout=0
    step_timeout=""
    step_has_continue_on_error=0
    step_continue_on_error=""
    step_paths=()
  }

  finalize_job() {
    finalize_step
    current_job=""
    job_prop_indent=-1
    in_steps=0
    step_indent=-1
  }

  while IFS= read -r line || [ -n "$line" ]; do
    line="${line%$'\r'}"

    trim "$line"
    stripped="$REPLY"
    if [ -z "$stripped" ] || [[ "$stripped" == \#* ]]; then
      continue
    fi

    leading_spaces "$line"
    indent="$REPLY"

    if [ "$in_block_scalar" -eq 1 ]; then
      if [ "$indent" -gt "$block_scalar_indent" ]; then
        if [ "$block_scalar_is_path" -eq 1 ]; then
          strip_quotes "$stripped"
          trim "$REPLY"
          if [ -n "$REPLY" ]; then
            step_paths+=("$REPLY")
          fi
        fi
        continue
      fi
      in_block_scalar=0
      block_scalar_indent=-1
      block_scalar_is_path=0
    fi

    trim "${stripped%%#*}"
    no_comment="$REPLY"

    if [ "$in_jobs" -eq 1 ]; then
      if [ "$indent" -eq 0 ]; then
        finalize_job
        in_jobs=0
        job_indent=-1
      else
        if [ "$job_indent" -eq -1 ]; then
          job_indent="$indent"
        fi

        if [ "$indent" -eq "$job_indent" ]; then
          finalize_job
          if [[ "$no_comment" == *:* ]]; then
            trim "${no_comment%%:*}"
            strip_quotes "$REPLY"
            current_job="$REPLY"
          fi
          continue
        fi

        if [ "$indent" -gt "$job_indent" ]; then
          if [ "$job_prop_indent" -eq -1 ]; then
            job_prop_indent="$indent"
          fi

          if [ "$indent" -eq "$job_prop_indent" ]; then
            if [ "$in_steps" -eq 1 ]; then
              finalize_step
              in_steps=0
              step_indent=-1
            fi
            if [[ "$no_comment" =~ ^steps:[[:space:]]*$ ]]; then
              in_steps=1
              step_indent=-1
            elif [[ "$no_comment" =~ :[[:space:]]*[\|\>][+-]?[0-9]*$ ]]; then
              in_block_scalar=1
              block_scalar_indent="$indent"
              block_scalar_is_path=0
            fi
            continue
          fi

          if [ "$in_steps" -eq 1 ]; then
            if [ "$step_indent" -eq -1 ] && [[ "$no_comment" == -* ]]; then
              step_indent="$indent"
            fi

            if [ "$indent" -eq "$step_indent" ] && [[ "$no_comment" =~ ^-[[:space:]]*(.*)$ ]]; then
              trim "${BASH_REMATCH[1]}"
              after_dash="$REPLY"
              finalize_step
              in_step=1
              if [[ "$after_dash" == *:* ]]; then
                trim "${after_dash%%:*}"
                strip_quotes "$REPLY"
                key="$REPLY"
                trim "${after_dash#*:}"
                val="$REPLY"
                if [[ "$val" =~ ^[\|\>][+-]?[0-9]*$ ]]; then
                  in_block_scalar=1
                  block_scalar_indent="$indent"
                  block_scalar_is_path=0
                else
                  record_step_entry "$key" "$val" "$((indent + 2))"
                fi
              fi
              continue
            fi

            if [ "$in_step" -eq 1 ] && [ "$indent" -gt "$step_indent" ]; then
              if [ "$in_with" -eq 1 ]; then
                if [ "$indent" -le "$with_parent_indent" ]; then
                  in_with=0
                  with_parent_indent=-1
                else
                  if [[ "$no_comment" == *:* ]]; then
                    trim "${no_comment%%:*}"
                    strip_quotes "$REPLY"
                    key="$REPLY"
                    trim "${no_comment#*:}"
                    val="$REPLY"
                    if [[ "$val" =~ ^[\|\>][+-]?[0-9]*$ ]]; then
                      in_block_scalar=1
                      block_scalar_indent="$indent"
                      if [ "$key" = "path" ]; then
                        block_scalar_is_path=1
                      else
                        block_scalar_is_path=0
                      fi
                    else
                      record_with_entry "$key" "$val"
                    fi
                  fi
                  continue
                fi
              fi

              if [ "$step_key_indent" -eq -1 ]; then
                step_key_indent="$indent"
              fi

              if [ "$indent" -eq "$step_key_indent" ] && [[ "$no_comment" == *:* ]]; then
                trim "${no_comment%%:*}"
                strip_quotes "$REPLY"
                key="$REPLY"
                trim "${no_comment#*:}"
                val="$REPLY"
                if [[ "$val" =~ ^[\|\>][+-]?[0-9]*$ ]]; then
                  in_block_scalar=1
                  block_scalar_indent="$indent"
                  block_scalar_is_path=0
                else
                  record_step_entry "$key" "$val" "$indent"
                fi
                continue
              fi
            fi
          fi
        fi

        if [[ "$no_comment" =~ :[[:space:]]*[\|\>][+-]?[0-9]*$ ]]; then
          in_block_scalar=1
          block_scalar_indent="$indent"
          block_scalar_is_path=0
        fi
        continue
      fi
    fi

    if [ "$indent" -eq 0 ] && [[ "$no_comment" =~ ^jobs:[[:space:]]*$ ]]; then
      in_jobs=1
      job_indent=-1
      current_job=""
      continue
    fi

    if [[ "$no_comment" =~ :[[:space:]]*[\|\>][+-]?[0-9]*$ ]]; then
      in_block_scalar=1
      block_scalar_indent="$indent"
      block_scalar_is_path=0
    fi
  done < "$file"

  finalize_job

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

echo "xcresult uploads check passed ✓"
echo "  - checked ${checked_uploads} .xcresult upload step(s) across ${checked_files} workflow(s): all upload .tar.gz archives with explicit timeout-minutes and continue-on-error: true"
