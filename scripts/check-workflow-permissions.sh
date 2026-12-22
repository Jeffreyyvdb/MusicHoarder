#!/usr/bin/env bash
#
# Guards GitHub Actions workflows against missing or overly broad top-level permissions, and
# ensures read-only `actions/checkout` steps disable persisted git credentials.
#
# Rules enforced across .github/workflows/*.yml (and *.yaml):
#   1. Every workflow must declare an explicit top-level `permissions:` block restricted to empty
#      (`{}`) or read-only scopes (e.g. `contents: read`). Write permissions belong on the specific
#      jobs that need them, never at the workflow top level.
#   2. Every `actions/checkout` step in a job without `contents: write` must set
#      `persist-credentials: false` so `GITHUB_TOKEN` is not left in `.git/config`.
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
checked_readonly_checkouts=0

# In-place string helpers (set REPLY to avoid per-line subshell forks).
trim() {
  REPLY="$1"
  REPLY="${REPLY#"${REPLY%%[![:space:]]*}"}"
  REPLY="${REPLY%"${REPLY##*[![:space:]]}"}"
}

leading_spaces() {
  local s="$1"
  local rest="${s#"${s%%[^ ]*}"}"
  REPLY=$(( ${#s} - ${#rest} ))
}

strip_quotes() {
  REPLY="$1"
  if [[ "$REPLY" == \"*\" && "${#REPLY}" -ge 2 ]]; then
    REPLY="${REPLY#\"}"
    REPLY="${REPLY%\"}"
  elif [[ "$REPLY" == \'*\' && "${#REPLY}" -ge 2 ]]; then
    REPLY="${REPLY#\'}"
    REPLY="${REPLY%\'}"
  fi
}

check_file() {
  local file="$1"
  local rel="${file#"$ROOT"/}"
  local found=0
  local in_perms=0
  local has_entries=0
  local in_jobs=0
  local job_indent=-1
  local job_prop_indent=-1
  local current_job=""
  local in_job_perms=0
  local job_has_contents_write=0
  local in_steps=0
  local step_indent=-1
  local step_key_indent=-1
  local in_step=0
  local in_with=0
  local with_parent_indent=-1
  local step_name=""
  local step_uses=""
  local step_has_persist_credentials=0
  local step_persist_credentials=""
  local job_checkout_count=0
  local job_checkout_findings=()
  local in_block_scalar=0
  local block_scalar_indent=-1
  local file_fail=0
  local line stripped indent no_comment rhs inner entry key val after_dash step_label msg

  record_with_entry() {
    local wkey="$1"
    local wval="$2"
    if [ "$wkey" = "persist-credentials" ]; then
      step_has_persist_credentials=1
      step_persist_credentials="$wval"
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
    local persist_lc=""

    if [ "$in_step" -eq 0 ]; then
      return
    fi

    if [[ "$step_uses" == "actions/checkout" || "$step_uses" == actions/checkout@* ]]; then
      job_checkout_count=$((job_checkout_count + 1))

      if [ -n "$step_name" ]; then
        step_label="step '${step_name}'"
      else
        step_label="step '${step_uses}'"
      fi

      if [ "$step_has_persist_credentials" -eq 1 ]; then
        strip_quotes "$step_persist_credentials"
        persist_lc="${REPLY,,}"
      fi

      if [ "$persist_lc" != "false" ]; then
        if [ "$step_has_persist_credentials" -eq 1 ]; then
          job_checkout_findings+=("Job '${current_job}' (${step_label}) sets 'persist-credentials: ${step_persist_credentials}' instead of 'false'. Set 'persist-credentials: false' on read-only checkouts (jobs without 'contents: write').")
        else
          job_checkout_findings+=("Job '${current_job}' (${step_label}) invokes '${step_uses}' without 'persist-credentials: false'. Set 'persist-credentials: false' on read-only checkouts (jobs without 'contents: write').")
        fi
      fi
    fi

    in_step=0
    in_with=0
    with_parent_indent=-1
    step_key_indent=-1
    step_name=""
    step_uses=""
    step_has_persist_credentials=0
    step_persist_credentials=""
  }

  finalize_job() {
    finalize_step
    if [ -n "$current_job" ] && [ "$job_has_contents_write" -eq 0 ]; then
      checked_readonly_checkouts=$((checked_readonly_checkouts + job_checkout_count))
      if [ "${#job_checkout_findings[@]}" -gt 0 ]; then
        for msg in "${job_checkout_findings[@]}"; do
          echo "::error file=${rel}::${msg}"
        done
        file_fail=1
      fi
    fi
    current_job=""
    job_prop_indent=-1
    in_job_perms=0
    job_has_contents_write=0
    in_steps=0
    step_indent=-1
    job_checkout_count=0
    job_checkout_findings=()
  }

  while IFS= read -r line || [ -n "$line" ]; do
    # Strip trailing CR for CRLF safety.
    line="${line%$'\r'}"

    # Skip blank lines and full-line comments.
    trim "$line"
    stripped="$REPLY"
    if [ -z "$stripped" ] || [[ "$stripped" == \#* ]]; then
      continue
    fi

    leading_spaces "$line"
    indent="$REPLY"

    if [ "$in_block_scalar" -eq 1 ]; then
      if [ "$indent" -gt "$block_scalar_indent" ]; then
        continue
      fi
      in_block_scalar=0
      block_scalar_indent=-1
    fi

    trim "${stripped%%#*}"
    no_comment="$REPLY"

    if [ "$in_perms" -eq 1 ]; then
      # Indented line belongs to the top-level permissions mapping.
      if [ "$indent" -gt 0 ]; then
        has_entries=1
        entry="$no_comment"
        if [[ "$entry" != *:* ]]; then
          echo "::error file=${rel}::Unparseable top-level permission entry: '${entry}'"
          file_fail=1
          continue
        fi
        trim "${entry%%:*}"
        key="$REPLY"
        trim "${entry#*:}"
        strip_quotes "$REPLY"
        val="$REPLY"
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
            in_job_perms=0

            if [[ "$no_comment" =~ ^steps:[[:space:]]*$ ]]; then
              in_steps=1
              step_indent=-1
            elif [[ "$no_comment" =~ ^permissions:[[:space:]]*(.*)$ ]]; then
              trim "${BASH_REMATCH[1]}"
              rhs="$REPLY"
              if [ -z "$rhs" ]; then
                in_job_perms=1
              elif [[ "$rhs" =~ ^\{(.*)\}$ ]]; then
                trim "${BASH_REMATCH[1]}"
                inner="$REPLY"
                if [ -n "$inner" ]; then
                  IFS=',' read -r -a pairs <<< "$inner"
                  for entry in "${pairs[@]}"; do
                    trim "$entry"
                    entry="$REPLY"
                    [ -n "$entry" ] || continue
                    [[ "$entry" == *:* ]] || continue
                    trim "${entry%%:*}"
                    strip_quotes "$REPLY"
                    key="$REPLY"
                    trim "${entry#*:}"
                    strip_quotes "$REPLY"
                    val="$REPLY"
                    if [ "$key" = "contents" ] && [ "$val" = "write" ]; then
                      job_has_contents_write=1
                    fi
                  done
                fi
              else
                strip_quotes "$rhs"
                if [ "$REPLY" = "write-all" ]; then
                  job_has_contents_write=1
                fi
              fi
            elif [[ "$no_comment" =~ :[[:space:]]*[\|\>][+-]?[0-9]*$ ]]; then
              in_block_scalar=1
              block_scalar_indent="$indent"
            fi
            continue
          fi

          if [ "$in_job_perms" -eq 1 ]; then
            if [[ "$no_comment" == *:* ]]; then
              trim "${no_comment%%:*}"
              strip_quotes "$REPLY"
              key="$REPLY"
              trim "${no_comment#*:}"
              strip_quotes "$REPLY"
              val="$REPLY"
              if [ "$key" = "contents" ] && [ "$val" = "write" ]; then
                job_has_contents_write=1
              fi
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
        fi
        continue
      fi
    fi

    # Match top-level `permissions:` at column 0.
    if [ "$indent" -eq 0 ] && [[ "$line" =~ ^permissions:[[:space:]]*(.*)$ ]]; then
      found=1
      rhs="${BASH_REMATCH[1]}"
      # Strip inline comment and trim whitespace.
      trim "${rhs%%#*}"
      rhs="$REPLY"
      if [ -z "$rhs" ]; then
        in_perms=1
        has_entries=0
      elif [ "$rhs" = "{}" ]; then
        in_perms=0
      elif [[ "$rhs" =~ ^\{(.*)\}$ ]]; then
        trim "${BASH_REMATCH[1]}"
        inner="$REPLY"
        if [ -n "$inner" ]; then
          IFS=',' read -r -a pairs <<< "$inner"
          for entry in "${pairs[@]}"; do
            trim "$entry"
            entry="$REPLY"
            [ -n "$entry" ] || continue
            trim "${entry%%:*}"
            key="$REPLY"
            trim "${entry#*:}"
            strip_quotes "$REPLY"
            val="$REPLY"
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
      continue
    fi

    # Match top-level `jobs:` at column 0.
    if [ "$indent" -eq 0 ] && [[ "$no_comment" =~ ^jobs:[[:space:]]*$ ]]; then
      in_jobs=1
      job_indent=-1
      current_job=""
      continue
    fi

    if [[ "$no_comment" =~ :[[:space:]]*[\|\>][+-]?[0-9]*$ ]]; then
      in_block_scalar=1
      block_scalar_indent="$indent"
    fi
  done < "$file"

  finalize_job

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
echo "  - all ${checked_readonly_checkouts} read-only checkout steps disable persisted credentials"
