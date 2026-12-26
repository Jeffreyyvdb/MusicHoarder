#!/usr/bin/env bash
#
# Guards GitHub Actions workflows against:
#   1. Default-branch cache poisoning when a workflow triggered by `workflow_dispatch` or
#      `pull_request_target` checks out a PR ref (`refs/pull/...` or
#      `github.event.pull_request.head...`):
#      - `docker/build-push-action` steps must omit `cache-to` or gate it on
#        `github.event_name == 'pull_request'` with an empty fallback.
#      - `actions/cache` and `actions/cache/save` steps must be gated with a positive `if` on
#        `github.event_name == 'pull_request'` (`actions/cache/restore` is read-only and allowed).
#      - `actions/setup-node`, `actions/setup-python`, `actions/setup-java`, and `actions/setup-dotnet`
#        steps with a non-empty `with.cache` value other than `false` must be gated with a positive
#        `if` on `github.event_name == 'pull_request'`.
#      - `gradle/actions/setup-gradle` steps must be gated with a positive `if` on
#        `github.event_name == 'pull_request'`, set `cache-disabled: true`, or set `cache-read-only`
#        to `true` (or an expression that evaluates to `true` whenever
#        `github.event_name != 'pull_request'`).
#   2. Ungated cache writes in `pull_request` workflows (which bloat repository cache usage and
#      evict warm `main` Docker Buildx, NuGet, Bun, pip, setup-action, and Gradle caches):
#      - `actions/setup-node`, `actions/setup-python`, `actions/setup-java`, and
#        `actions/setup-dotnet` must not set a non-empty `cache:` value (other than `false`) unless
#        the step `if:` restricts writes to `push` on `refs/heads/main` (or
#        `github.event_name != 'pull_request'`).
#      - `gradle/actions/setup-gradle` must be gated with a non-PR `if:` (e.g. `push` on
#        `refs/heads/main` or `github.event_name != 'pull_request'`), set `cache-disabled: true`, or
#        set `cache-read-only` to `true` or a non-PR/main-only expression (e.g.
#        `${{ github.event_name != 'push' || github.ref != 'refs/heads/main' }}`).
#      - `actions/cache` and `actions/cache/save` (not read-only `actions/cache/restore`) must
#        gate out `pull_request` (e.g. `github.event_name == 'push' && github.ref == 'refs/heads/main'`),
#        even in workflows without a `push` trigger.
#      - `docker/build-push-action` `cache-to` must be omitted/empty or gated on `push` to
#        `refs/heads/main` (or a non-`pull_request` `if:`) so `pull_request` workflows never
#        write Buildx caches.
#   3. Multiple `main` cache writers in `push`-triggered workflows for local cached setup actions
#      (`./.github/actions/setup-dotnet-cached` and `./.github/actions/setup-bun-cached`):
#      - Writers are grouped by `(action, runs-on, working-directory)` (defaulting
#        `working-directory` to `frontend` for `setup-bun-cached`).
#      - At most one job per group may run in write mode; secondary jobs must set
#        `read-only-cache: 'true'` so parallel jobs never race to upload partial or duplicate
#        `main` caches.
#      - Matrix jobs must set `read-only-cache: 'true'` because parallel shards share one cache key.
#
# Usage:
#   bash scripts/check-workflow-cache-isolation.sh [workflows-dir]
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
checked_files=0
checked_pr_jobs=0
checked_pr_workflows=0
checked_push_workflows=0

# shellcheck source=scripts/lib/yaml-text.sh
# shellcheck disable=SC1091
source "$ROOT/scripts/lib/yaml-text.sh"

is_pr_only_if() {
  local cond
  trim "$1"
  strip_quotes "$REPLY"
  trim "$REPLY"
  cond="$REPLY"
  [ -n "$cond" ] || return 1

  # Strip optional ${{ ... }} wrapper.
  if [[ "$cond" =~ ^\$\{\{(.*)\}\}$ ]]; then
    trim "${BASH_REMATCH[1]}"
    cond="$REPLY"
  fi

  # Any logical OR could allow workflow_dispatch / pull_request_target through.
  if [[ "$cond" == *"||"* ]]; then
    return 1
  fi

  if [[ "$cond" =~ github\.event_name[[:space:]]*==[[:space:]]*[\'\"]pull_request[\'\"] ]]; then
    return 0
  fi

  return 1
}

# Narrower than is_non_pr_if: "not a pull request" also lets a workflow_dispatch run through.
is_push_if() {
  is_non_pr_if "$1" && [[ "$1" =~ github\.event_name[[:space:]]*==[[:space:]]*[\'\"]push[\'\"] ]]
}

is_non_pr_if() {
  local cond
  trim "$1"
  cond="$REPLY"
  [ -n "$cond" ] || return 1

  if [[ "$cond" =~ ^\$\{\{(.*)\}\}$ ]]; then
    trim "${BASH_REMATCH[1]}"
    cond="$REPLY"
  fi

  # Any logical OR could allow pull_request through.
  if [[ "$cond" == *"||"* ]]; then
    return 1
  fi

  if [[ "$cond" =~ github\.event_name[[:space:]]*==[[:space:]]*[\'\"]push[\'\"] ]]; then
    return 0
  fi

  if [[ "$cond" =~ github\.event_name[[:space:]]*!=[[:space:]]*[\'\"]pull_request[\'\"] ]]; then
    return 0
  fi

  return 1
}

gated_cache_to() {
  local val inner after_or regex

  trim "$1"
  val="$REPLY"
  if [ -z "$val" ] || [ "$val" = "''" ] || [ "$val" = '""' ]; then
    return 0
  fi
  if [ "$val" = "<block-scalar>" ]; then
    return 1
  fi

  strip_quotes "$val"
  val="$REPLY"
  if ! [[ "$val" =~ ^\$\{\{(.*)\}\}$ ]]; then
    return 1
  fi

  trim "${BASH_REMATCH[1]}"
  inner="$REPLY"
  shift
  for regex in "$@"; do
    if ! [[ "$inner" =~ $regex ]]; then
      return 1
    fi
  done

  # If a fallback branch is provided with ||, it must evaluate to an empty string.
  if [[ "$inner" == *"||"* ]]; then
    trim "${inner##*\|\|}"
    after_or="$REPLY"
    if [ "$after_or" != "''" ] && [ "$after_or" != '""' ]; then
      return 1
    fi
  fi

  return 0
}

is_pr_gated_cache_to() {
  gated_cache_to "$1" "github\\.event_name[[:space:]]*==[[:space:]]*['\"]pull_request['\"][[:space:]]*&&"
}

is_main_push_gated_cache_to() {
  gated_cache_to "$1" \
    "github\\.event_name[[:space:]]*==[[:space:]]*['\"]push['\"]" \
    "github\\.ref[[:space:]]*==[[:space:]]*['\"]refs/heads/main['\"]" \
    "&&"
}

is_main_only_read_only_expr() {
  local inner="$1"

  # github.event_name != 'push' || github.ref != 'refs/heads/main'
  if [[ "$inner" =~ ^\(?(github\.event_name[[:space:]]*!=[[:space:]]*[\'\"]push[\'\"][[:space:]]*\|\|[[:space:]]*github\.ref[[:space:]]*!=[[:space:]]*[\'\"]refs/heads/main[\'\"]|github\.ref[[:space:]]*!=[[:space:]]*[\'\"]refs/heads/main[\'\"][[:space:]]*\|\|[[:space:]]*github\.event_name[[:space:]]*!=[[:space:]]*[\'\"]push[\'\"])\)?([[:space:]]*\&\&[[:space:]]*[\'\"]?true[\'\"]?[[:space:]]*\|\|[[:space:]]*[\'\"]?false[\'\"]?)?$ ]]; then
    return 0
  fi

  return 1
}

safe_read_only_cache() {
  local val unquoted val_lc inner regex

  trim "$1"
  val="$REPLY"
  [ -n "$val" ] || return 1

  strip_quotes "$val"
  unquoted="$REPLY"
  val_lc="${unquoted,,}"
  if [ "$val_lc" = "true" ]; then
    return 0
  fi

  if ! [[ "$unquoted" =~ ^\$\{\{(.*)\}\}$ ]]; then
    return 1
  fi

  trim "${BASH_REMATCH[1]}"
  inner="$REPLY"

  if is_main_only_read_only_expr "$inner"; then
    return 0
  fi

  shift
  for regex in "$@"; do
    if [[ "$inner" =~ $regex ]]; then
      return 0
    fi
  done

  return 1
}

is_safe_read_only_cache() {
  safe_read_only_cache "$1" \
    "^github\\.event_name[[:space:]]*!=[[:space:]]*['\"]pull_request['\"]$" \
    "^github\\.event_name[[:space:]]*!=[[:space:]]*['\"]pull_request['\"][[:space:]]*&&[[:space:]]*['\"]?true['\"]?[[:space:]]*\\|\\|[[:space:]]*['\"]?false['\"]?$"
}

is_yaml_true() {
  local val unquoted val_lc

  trim "$1"
  val="$REPLY"
  strip_quotes "$val"
  trim "$REPLY"
  unquoted="$REPLY"
  val_lc="${unquoted,,}"
  [ "$val_lc" = "true" ]
}

is_setup_cache_enabled() {
  local val unquoted val_lc

  trim "$1"
  val="$REPLY"
  strip_quotes "$val"
  trim "$REPLY"
  unquoted="$REPLY"
  val_lc="${unquoted,,}"
  if [ -z "$val_lc" ] || [ "$val_lc" = "false" ]; then
    return 1
  fi
  return 0
}

is_pr_read_only_cache() {
  safe_read_only_cache "$1" \
    "^github\\.event_name[[:space:]]*==[[:space:]]*['\"]pull_request['\"]([[:space:]]*&&[[:space:]]*['\"]?true['\"]?[[:space:]]*\\|\\|[[:space:]]*['\"]?false['\"]?)?$"
}

check_file() {
  local file="$1"
  local rel="${file#"$ROOT"/}"
  local in_on=0
  local on_indent=-1
  local triggers_workflow_dispatch=0
  local triggers_pull_request_target=0
  local triggers_pull_request=0
  local triggers_push=0
  local in_jobs=0
  local job_indent=-1
  local job_prop_indent=-1
  local current_job=""
  local job_runs_on=""
  local in_runs_on=0
  local in_strategy=0
  local strategy_prop_indent=-1
  local job_has_matrix=0
  local job_checks_out_pr_ref=0
  local in_steps=0
  local step_indent=-1
  local step_key_indent=-1
  local in_step=0
  local in_with=0
  local with_parent_indent=-1
  local step_name=""
  local step_uses=""
  local step_if=""
  local step_checkout_ref=""
  local step_has_cache_to=0
  local step_cache_to=""
  local step_has_cache=0
  local step_cache=""
  local step_has_cache_disabled=0
  local step_cache_disabled=""
  local step_has_cache_read_only=0
  local step_cache_read_only=""
  local step_has_read_only_cache=0
  local step_read_only_cache=""
  local step_has_working_directory=0
  local step_working_directory=""
  local in_block_scalar=0
  local block_scalar_indent=-1
  local file_fail=0
  local file_pr_jobs=0
  local job_findings=()
  local file_findings=()
  local pr_workflow_findings=()
  local push_workflow_findings=()
  local -A main_cache_writers=()
  local line stripped indent no_comment rhs inner item key val after_dash step_label msg reasons

  record_trigger() {
    case "$1" in
      workflow_dispatch)
        triggers_workflow_dispatch=1
        ;;
      pull_request_target)
        triggers_pull_request_target=1
        ;;
      pull_request)
        triggers_pull_request=1
        ;;
      push)
        triggers_push=1
        ;;
    esac
  }

  record_with_entry() {
    local wkey="$1"
    local wval="$2"
    case "$wkey" in
      ref)
        step_checkout_ref="$wval"
        ;;
      cache-to)
        step_has_cache_to=1
        step_cache_to="$wval"
        ;;
      cache)
        step_has_cache=1
        step_cache="$wval"
        ;;
      cache-disabled)
        step_has_cache_disabled=1
        step_cache_disabled="$wval"
        ;;
      cache-read-only)
        step_has_cache_read_only=1
        step_cache_read_only="$wval"
        ;;
      read-only-cache)
        step_has_read_only_cache=1
        step_read_only_cache="$wval"
        ;;
      working-directory)
        step_has_working_directory=1
        step_working_directory="$wval"
        ;;
    esac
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
      if)
        step_if="$sval"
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
    if [ "$in_step" -eq 0 ]; then
      return
    fi

    if [ -n "$step_name" ]; then
      step_label="step '${step_name}'"
    elif [ -n "$step_uses" ]; then
      step_label="step '${step_uses}'"
    else
      step_label="unnamed step"
    fi

    if [[ "$step_uses" == "actions/checkout" || "$step_uses" == actions/checkout@* ]]; then
      if [[ "$step_checkout_ref" == *"refs/pull/"* || "$step_checkout_ref" == *"github.event.pull_request.head"* ]]; then
        job_checks_out_pr_ref=1
      fi
    elif [[ "$step_uses" == "docker/build-push-action" || "$step_uses" == docker/build-push-action@* ]]; then
      if [ "$step_has_cache_to" -eq 1 ]; then
        if ! is_pr_only_if "$step_if" && ! is_push_if "$step_if"; then
          if ! is_pr_gated_cache_to "$step_cache_to" && ! is_main_push_gated_cache_to "$step_cache_to"; then
            job_findings+=("Job '${current_job}' (${step_label}) sets 'cache-to' without gating on \"github.event_name == 'pull_request'\". Gate it with \"\${{ github.event_name == 'pull_request' && '...' || '' }}\" so default-branch caches are not poisoned.")
          fi
        fi

        if ! is_non_pr_if "$step_if" && ! is_main_push_gated_cache_to "$step_cache_to"; then
          if ! is_pr_gated_cache_to "$step_cache_to"; then
            pr_workflow_findings+=("Job '${current_job}' (${step_label}) sets ungated 'cache-to' in a pull_request workflow. Omit 'cache-to' or gate it with \"\${{ github.event_name == 'push' && github.ref == 'refs/heads/main' && '...' || '' }}\" so pull requests do not write caches.")
          else
            pr_workflow_findings+=("Job '${current_job}' (${step_label}) writes Buildx caches on pull_request. Omit 'cache-to' or gate it on \"github.event_name == 'push' && github.ref == 'refs/heads/main'\" so pull requests do not write Buildx caches.")
          fi
        fi
      fi
    elif [[ "$step_uses" == "actions/cache" || "$step_uses" == actions/cache@* || "$step_uses" == "actions/cache/save" || "$step_uses" == actions/cache/save@* ]]; then
      if ! is_pr_only_if "$step_if"; then
        job_findings+=("Job '${current_job}' (${step_label}) invokes '${step_uses}' without gating on \"github.event_name == 'pull_request'\". Gate it with \"if: github.event_name == 'pull_request'\" (and use 'actions/cache/restore' for non-pull_request runs) so default-branch caches are not poisoned.")
      fi
      if ! is_non_pr_if "$step_if"; then
        local cache_action="${step_uses%%@*}"
        if [ -z "$step_if" ]; then
          pr_workflow_findings+=("Job '${current_job}' (${step_label}) invokes ungated '${cache_action}' in a pull_request workflow. Gate writes with \"if: github.event_name == 'push' && github.ref == 'refs/heads/main'\" and pair with 'actions/cache/restore' for non-main runs.")
        else
          pr_workflow_findings+=("Job '${current_job}' (${step_label}) invokes '${cache_action}' with 'if: ${step_if}' in a pull_request workflow. Gate writes with \"if: github.event_name == 'push' && github.ref == 'refs/heads/main'\" and pair with 'actions/cache/restore' for non-main runs.")
        fi
      fi
    elif [[ "$step_uses" == "actions/setup-node" || "$step_uses" == actions/setup-node@* || \
            "$step_uses" == "actions/setup-python" || "$step_uses" == actions/setup-python@* || \
            "$step_uses" == "actions/setup-java" || "$step_uses" == actions/setup-java@* || \
            "$step_uses" == "actions/setup-dotnet" || "$step_uses" == actions/setup-dotnet@* ]]; then
      if [ "$step_has_cache" -eq 1 ] && is_setup_cache_enabled "$step_cache"; then
        if ! is_pr_only_if "$step_if"; then
          job_findings+=("Job '${current_job}' (${step_label}) invokes '${step_uses}' with 'cache: ${step_cache}' without gating on \"github.event_name == 'pull_request'\". Gate the step with \"if: github.event_name == 'pull_request'\" or omit 'cache' so default-branch caches are not poisoned.")
        fi
        if ! is_non_pr_if "$step_if"; then
          pr_workflow_findings+=("Job '${current_job}' (${step_label}) enables 'cache: ${step_cache}' on '${step_uses}' in a pull_request workflow, which saves PR-scoped caches on misses. Remove 'cache' and use 'actions/cache' (gated on push to refs/heads/main) plus 'actions/cache/restore'.")
        fi
      fi
    elif [[ "$step_uses" == "gradle/actions/setup-gradle" || "$step_uses" == gradle/actions/setup-gradle@* ]]; then
      if ! is_pr_only_if "$step_if"; then
        if [ "$step_has_cache_disabled" -eq 1 ] && is_yaml_true "$step_cache_disabled"; then
          :
        elif [ "$step_has_cache_read_only" -eq 1 ] && is_safe_read_only_cache "$step_cache_read_only"; then
          :
        elif [ "$step_has_cache_read_only" -eq 1 ]; then
          job_findings+=("Job '${current_job}' (${step_label}) invokes '${step_uses}' with unsafe 'cache-read-only: ${step_cache_read_only}'. Gate the step with \"if: github.event_name == 'pull_request'\", set \"cache-disabled: true\", or set \"cache-read-only: \${{ github.event_name != 'pull_request' }}\" (or 'true') so default-branch caches are not poisoned.")
        else
          job_findings+=("Job '${current_job}' (${step_label}) invokes '${step_uses}' without isolating its cache. Gate the step with \"if: github.event_name == 'pull_request'\", set \"cache-disabled: true\", or set \"cache-read-only: \${{ github.event_name != 'pull_request' }}\" (or 'true') so default-branch caches are not poisoned.")
        fi
      fi
      if ! is_non_pr_if "$step_if"; then
        if [ "$step_has_cache_disabled" -eq 1 ] && is_yaml_true "$step_cache_disabled"; then
          :
        elif [ "$step_has_cache_read_only" -eq 1 ] && is_pr_read_only_cache "$step_cache_read_only"; then
          :
        elif [ "$step_has_cache_read_only" -eq 1 ]; then
          pr_workflow_findings+=("Job '${current_job}' (${step_label}) invokes '${step_uses}' with 'cache-read-only: ${step_cache_read_only}', which allows cache writes on pull requests. Set \"cache-disabled: true\" or \"cache-read-only: \${{ github.event_name != 'push' || github.ref != 'refs/heads/main' }}\" (or 'true').")
        else
          pr_workflow_findings+=("Job '${current_job}' (${step_label}) invokes '${step_uses}' without 'cache-read-only' or 'cache-disabled: true'. Set \"cache-disabled: true\" or \"cache-read-only: \${{ github.event_name != 'push' || github.ref != 'refs/heads/main' }}\" (or 'true') so pull requests do not write Gradle caches.")
        fi
      fi
    elif [[ "$step_uses" == "./.github/actions/setup-dotnet-cached" || "$step_uses" == "./.github/actions/setup-bun-cached" ]]; then
      if ! { [ "$step_has_read_only_cache" -eq 1 ] && is_yaml_true "$step_read_only_cache"; } && ! is_pr_only_if "$step_if"; then
        local runs_on_key="${job_runs_on:-<unspecified>}"
        local wdir_key=""
        local group_desc=""
        if [ "$step_uses" = "./.github/actions/setup-bun-cached" ]; then
          if [ "$step_has_working_directory" -eq 1 ]; then
            trim "$step_working_directory"
            strip_quotes "$REPLY"
            trim "$REPLY"
            wdir_key="$REPLY"
          fi
          wdir_key="${wdir_key#./}"
          wdir_key="${wdir_key%/}"
          if [ -z "$wdir_key" ]; then
            wdir_key="frontend"
          fi
          group_desc="${step_uses} (runs-on: ${runs_on_key}, working-directory: ${wdir_key})"
        else
          group_desc="${step_uses} (runs-on: ${runs_on_key})"
        fi
        local group_key="${step_uses}|${runs_on_key}|${wdir_key}"
        if [ "$job_has_matrix" -eq 1 ]; then
          push_workflow_findings+=("Matrix job '${current_job}' (${step_label}) invokes ${group_desc} in write mode on push to main; parallel matrix shards share one cache key. Set \"read-only-cache: 'true'\" on matrix jobs so only one non-matrix job writes the main cache.")
        elif [ -n "${main_cache_writers[$group_key]+x}" ]; then
          push_workflow_findings+=("Job '${current_job}' (${step_label}) duplicates main cache writer '${main_cache_writers[$group_key]}' for ${group_desc}. Set \"read-only-cache: 'true'\" on secondary jobs so only one canonical job writes each main cache key.")
        else
          main_cache_writers["$group_key"]="${current_job}"
        fi
      fi
    fi

    in_step=0
    in_with=0
    with_parent_indent=-1
    step_key_indent=-1
    step_name=""
    step_uses=""
    step_if=""
    step_checkout_ref=""
    step_has_cache_to=0
    step_cache_to=""
    step_has_cache=0
    step_cache=""
    step_has_cache_disabled=0
    step_cache_disabled=""
    step_has_cache_read_only=0
    step_cache_read_only=""
    step_has_read_only_cache=0
    step_read_only_cache=""
    step_has_working_directory=0
    step_working_directory=""
  }

  finalize_job() {
    finalize_step
    if [ -n "$current_job" ] && [ "$job_checks_out_pr_ref" -eq 1 ]; then
      file_pr_jobs=$((file_pr_jobs + 1))
      if [ "${#job_findings[@]}" -gt 0 ]; then
        file_findings+=("${job_findings[@]}")
      fi
    fi
    current_job=""
    job_prop_indent=-1
    job_runs_on=""
    in_runs_on=0
    in_strategy=0
    strategy_prop_indent=-1
    job_has_matrix=0
    job_checks_out_pr_ref=0
    job_findings=()
    in_steps=0
    step_indent=-1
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

    if [ "$in_on" -eq 1 ]; then
      if [ "$indent" -eq 0 ]; then
        in_on=0
        on_indent=-1
      else
        if [ "$on_indent" -eq -1 ]; then
          on_indent="$indent"
        fi

        if [ "$indent" -eq "$on_indent" ]; then
          if [[ "$no_comment" == *:* ]]; then
            trim "${no_comment%%:*}"
            strip_quotes "$REPLY"
            record_trigger "$REPLY"
          elif [[ "$no_comment" =~ ^-[[:space:]]*(.+)$ ]]; then
            trim "${BASH_REMATCH[1]}"
            strip_quotes "$REPLY"
            record_trigger "$REPLY"
          fi
        fi

        if [[ "$no_comment" =~ :[[:space:]]*[\|\>][+-]?[0-9]*$ ]]; then
          in_block_scalar=1
          block_scalar_indent="$indent"
        fi
        continue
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
            in_runs_on=0
            in_strategy=0
            strategy_prop_indent=-1
            if [[ "$no_comment" =~ ^steps:[[:space:]]*$ ]]; then
              in_steps=1
              step_indent=-1
            elif [[ "$no_comment" =~ ^runs-on:[[:space:]]*(.*)$ ]]; then
              trim "${BASH_REMATCH[1]}"
              strip_quotes "$REPLY"
              trim "$REPLY"
              if [ -n "$REPLY" ]; then
                job_runs_on="$REPLY"
              else
                in_runs_on=1
              fi
            elif [[ "$no_comment" =~ ^strategy:[[:space:]]*(.*)$ ]]; then
              trim "${BASH_REMATCH[1]}"
              if [ -z "$REPLY" ]; then
                in_strategy=1
                strategy_prop_indent=-1
              elif [[ "$REPLY" == *matrix* ]]; then
                job_has_matrix=1
              fi
            elif [[ "$no_comment" =~ :[[:space:]]*[\|\>][+-]?[0-9]*$ ]]; then
              in_block_scalar=1
              block_scalar_indent="$indent"
            fi
            continue
          fi

          if [ "$in_runs_on" -eq 1 ]; then
            if [[ "$no_comment" =~ ^-[[:space:]]*(.+)$ ]]; then
              trim "${BASH_REMATCH[1]}"
              strip_quotes "$REPLY"
              trim "$REPLY"
              if [ -n "$REPLY" ]; then
                if [ -n "$job_runs_on" ]; then
                  job_runs_on="${job_runs_on},${REPLY}"
                else
                  job_runs_on="$REPLY"
                fi
              fi
            fi
            continue
          fi

          if [ "$in_strategy" -eq 1 ]; then
            if [ "$strategy_prop_indent" -eq -1 ]; then
              strategy_prop_indent="$indent"
            fi
            if [ "$indent" -eq "$strategy_prop_indent" ] && [[ "$no_comment" =~ ^matrix: ]]; then
              job_has_matrix=1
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
                      if [ "$key" = "cache-to" ] || [ "$key" = "cache" ] || [ "$key" = "cache-disabled" ] || [ "$key" = "cache-read-only" ] || [ "$key" = "read-only-cache" ] || [ "$key" = "working-directory" ]; then
                        record_with_entry "$key" "<block-scalar>"
                      fi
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

    # Match top-level `on:` at column 0.
    if [ "$indent" -eq 0 ] && [[ "$no_comment" =~ ^[\'\"]?on[\'\"]?:[[:space:]]*(.*)$ ]]; then
      trim "${BASH_REMATCH[1]}"
      rhs="$REPLY"
      if [ -z "$rhs" ]; then
        in_on=1
        on_indent=-1
      elif [[ "$rhs" =~ ^\[(.*)\]$ ]]; then
        inner="${BASH_REMATCH[1]}"
        IFS=',' read -r -a items <<< "$inner"
        for item in "${items[@]}"; do
          trim "$item"
          strip_quotes "$REPLY"
          record_trigger "$REPLY"
        done
      else
        strip_quotes "$rhs"
        record_trigger "$REPLY"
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

  if [ "$triggers_workflow_dispatch" -eq 1 ] || [ "$triggers_pull_request_target" -eq 1 ]; then
    checked_pr_jobs=$((checked_pr_jobs + file_pr_jobs))
    if [ "${#file_findings[@]}" -gt 0 ]; then
      if [ "$triggers_workflow_dispatch" -eq 1 ] && [ "$triggers_pull_request_target" -eq 1 ]; then
        reasons="workflow_dispatch and pull_request_target"
      elif [ "$triggers_workflow_dispatch" -eq 1 ]; then
        reasons="workflow_dispatch"
      else
        reasons="pull_request_target"
      fi
      for msg in "${file_findings[@]}"; do
        echo "::error file=${rel}::Workflow triggers on ${reasons} and checks out a PR ref: ${msg}"
      done
      file_fail=1
    fi
  fi

  if [ "$triggers_pull_request" -eq 1 ]; then
    checked_pr_workflows=$((checked_pr_workflows + 1))
    if [ "${#pr_workflow_findings[@]}" -gt 0 ]; then
      for msg in "${pr_workflow_findings[@]}"; do
        echo "::error file=${rel}::Workflow triggers on pull_request: ${msg}"
      done
      file_fail=1
    fi
  fi

  if [ "$triggers_push" -eq 1 ]; then
    checked_push_workflows=$((checked_push_workflows + 1))
    if [ "${#push_workflow_findings[@]}" -gt 0 ]; then
      for msg in "${push_workflow_findings[@]}"; do
        echo "::error file=${rel}::Workflow triggers on push: ${msg}"
      done
      file_fail=1
    fi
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

echo "workflow cache isolation check passed ✓"
echo "  - checked ${checked_files} workflows (${checked_pr_jobs} PR-checkout jobs under workflow_dispatch/pull_request_target, ${checked_pr_workflows} pull_request workflows, ${checked_push_workflows} push workflows): all Buildx, Bun, .NET, pip, actions/cache, setup-action, and Gradle caches are isolated and gated"
