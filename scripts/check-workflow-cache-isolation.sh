#!/usr/bin/env bash
#
# Guards GitHub Actions workflows against:
#   1. Default-branch cache poisoning when a workflow triggered by `workflow_dispatch` or
#      `pull_request_target` checks out a PR ref (`refs/pull/...` or
#      `github.event.pull_request.head...`):
#      - `docker/build-push-action` steps must omit `cache-to` or gate it on
#        `github.event_name == 'pull_request'` with an empty fallback.
#      - `./.github/actions/setup-bun-cached` and `./.github/actions/setup-dotnet-cached` steps must
#        set `read-only-cache` to `'true'` (or an expression that evaluates to `'true'` whenever
#        `github.event_name != 'pull_request'`).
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
#      - `./.github/actions/setup-bun-cached` and `./.github/actions/setup-dotnet-cached` must set
#        `read-only-cache` to `'true'` or a non-PR/main-only expression (e.g.
#        `${{ github.event_name != 'push' || github.ref != 'refs/heads/main' }}`).
#      - `actions/setup-node`, `actions/setup-python`, `actions/setup-java`, and
#        `actions/setup-dotnet` must not set a non-empty `cache:` value (other than `false`) unless
#        the step `if:` restricts writes to `push` on `refs/heads/main` (or
#        `github.event_name != 'pull_request'`).
#      - `gradle/actions/setup-gradle` must be gated with a non-PR `if:` (e.g. `push` on
#        `refs/heads/main` or `github.event_name != 'pull_request'`), set `cache-disabled: true`, or
#        set `cache-read-only` to `true` or a non-PR/main-only expression (e.g.
#        `${{ github.event_name != 'push' || github.ref != 'refs/heads/main' }}`).
#      - `actions/cache` (not `actions/cache/restore`) must not be ungated; on `push` + `pull_request`
#        workflows it must gate out `pull_request` (e.g. `github.event_name == 'push' && github.ref == 'refs/heads/main'`).
#      - `docker/build-push-action` `cache-to` must be omitted/empty or gated so PRs do not perform
#        ungated cache writes (and `push` + `pull_request` workflows only export caches on `main`).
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

is_pr_gated_cache_to() {
  local val inner after_or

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
  if ! [[ "$inner" =~ github\.event_name[[:space:]]*==[[:space:]]*[\'\"]pull_request[\'\"][[:space:]]*\&\& ]]; then
    return 1
  fi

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

is_main_push_gated_cache_to() {
  local val inner after_or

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
  if ! [[ "$inner" =~ github\.event_name[[:space:]]*==[[:space:]]*[\'\"]push[\'\"] ]]; then
    return 1
  fi
  if ! [[ "$inner" =~ github\.ref[[:space:]]*==[[:space:]]*[\'\"]refs/heads/main[\'\"] ]]; then
    return 1
  fi
  if [[ "$inner" != *"&&"* ]]; then
    return 1
  fi

  if [[ "$inner" == *"||"* ]]; then
    trim "${inner##*\|\|}"
    after_or="$REPLY"
    if [ "$after_or" != "''" ] && [ "$after_or" != '""' ]; then
      return 1
    fi
  fi

  return 0
}

is_main_only_read_only_expr() {
  local inner="$1"

  # github.event_name != 'push' || github.ref != 'refs/heads/main'
  if [[ "$inner" =~ ^\(?(github\.event_name[[:space:]]*!=[[:space:]]*[\'\"]push[\'\"][[:space:]]*\|\|[[:space:]]*github\.ref[[:space:]]*!=[[:space:]]*[\'\"]refs/heads/main[\'\"]|github\.ref[[:space:]]*!=[[:space:]]*[\'\"]refs/heads/main[\'\"][[:space:]]*\|\|[[:space:]]*github\.event_name[[:space:]]*!=[[:space:]]*[\'\"]push[\'\"])\)?([[:space:]]*\&\&[[:space:]]*[\'\"]?true[\'\"]?[[:space:]]*\|\|[[:space:]]*[\'\"]?false[\'\"]?)?$ ]]; then
    return 0
  fi

  # !(github.event_name == 'push' && github.ref == 'refs/heads/main')
  if [[ "$inner" =~ ^!\([[:space:]]*(github\.event_name[[:space:]]*==[[:space:]]*[\'\"]push[\'\"][[:space:]]*\&\&[[:space:]]*github\.ref[[:space:]]*==[[:space:]]*[\'\"]refs/heads/main[\'\"]|github\.ref[[:space:]]*==[[:space:]]*[\'\"]refs/heads/main[\'\"][[:space:]]*\&\&[[:space:]]*github\.event_name[[:space:]]*==[[:space:]]*[\'\"]push[\'\"])[[:space:]]*\)([[:space:]]*\&\&[[:space:]]*[\'\"]?true[\'\"]?[[:space:]]*\|\|[[:space:]]*[\'\"]?false[\'\"]?)?$ ]]; then
    return 0
  fi

  # github.event_name == 'push' && github.ref == 'refs/heads/main' && 'false' || 'true'
  if [[ "$inner" =~ ^\(?(github\.event_name[[:space:]]*==[[:space:]]*[\'\"]push[\'\"][[:space:]]*\&\&[[:space:]]*github\.ref[[:space:]]*==[[:space:]]*[\'\"]refs/heads/main[\'\"]|github\.ref[[:space:]]*==[[:space:]]*[\'\"]refs/heads/main[\'\"][[:space:]]*\&\&[[:space:]]*github\.event_name[[:space:]]*==[[:space:]]*[\'\"]push[\'\"])\)?[[:space:]]*\&\&[[:space:]]*[\'\"]?false[\'\"]?[[:space:]]*\|\|[[:space:]]*[\'\"]?true[\'\"]?$ ]]; then
    return 0
  fi

  return 1
}

is_safe_read_only_cache() {
  local val unquoted val_lc inner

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

  if [[ "$inner" =~ ^github\.event_name[[:space:]]*!=[[:space:]]*[\'\"]pull_request[\'\"]$ ]]; then
    return 0
  fi

  if [[ "$inner" =~ ^github\.event_name[[:space:]]*!=[[:space:]]*[\'\"]pull_request[\'\"][[:space:]]*\&\&[[:space:]]*[\'\"]?true[\'\"]?[[:space:]]*\|\|[[:space:]]*[\'\"]?false[\'\"]?$ ]]; then
    return 0
  fi

  if [[ "$inner" =~ ^github\.event_name[[:space:]]*==[[:space:]]*[\'\"]pull_request[\'\"][[:space:]]*\&\&[[:space:]]*[\'\"]?false[\'\"]?[[:space:]]*\|\|[[:space:]]*[\'\"]?true[\'\"]?$ ]]; then
    return 0
  fi

  return 1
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
  local val unquoted val_lc inner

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

  if [[ "$inner" =~ ^github\.event_name[[:space:]]*==[[:space:]]*[\'\"]pull_request[\'\"]([[:space:]]*\&\&[[:space:]]*[\'\"]?true[\'\"]?[[:space:]]*\|\|[[:space:]]*[\'\"]?false[\'\"]?)?$ ]]; then
    return 0
  fi

  if [[ "$inner" =~ ^github\.event_name[[:space:]]*!=[[:space:]]*[\'\"]push[\'\"]([[:space:]]*\&\&[[:space:]]*[\'\"]?true[\'\"]?[[:space:]]*\|\|[[:space:]]*[\'\"]?false[\'\"]?)?$ ]]; then
    return 0
  fi

  return 1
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
  local step_has_read_only_cache=0
  local step_read_only_cache=""
  local step_has_cache=0
  local step_cache=""
  local step_has_cache_disabled=0
  local step_cache_disabled=""
  local step_has_cache_read_only=0
  local step_cache_read_only=""
  local in_block_scalar=0
  local block_scalar_indent=-1
  local file_fail=0
  local file_pr_jobs=0
  local job_findings=()
  local file_findings=()
  local pr_workflow_findings=()
  local pr_push_only_cache_findings=()
  local pr_push_only_buildx_findings=()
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
      read-only-cache)
        step_has_read_only_cache=1
        step_read_only_cache="$wval"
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
        if ! is_pr_only_if "$step_if" && ! is_non_pr_if "$step_if"; then
          if ! is_pr_gated_cache_to "$step_cache_to" && ! is_main_push_gated_cache_to "$step_cache_to"; then
            job_findings+=("Job '${current_job}' (${step_label}) sets 'cache-to' without gating on \"github.event_name == 'pull_request'\". Gate it with \"\${{ github.event_name == 'pull_request' && '...' || '' }}\" so default-branch caches are not poisoned.")
          fi
        fi

        if ! is_non_pr_if "$step_if" && ! is_main_push_gated_cache_to "$step_cache_to"; then
          if ! is_pr_gated_cache_to "$step_cache_to"; then
            pr_workflow_findings+=("Job '${current_job}' (${step_label}) sets ungated 'cache-to' in a pull_request workflow. Gate it with \"\${{ github.event_name == 'push' && github.ref == 'refs/heads/main' && '...' || '' }}\" so pull requests do not write caches.")
          else
            pr_push_only_buildx_findings+=("Job '${current_job}' (${step_label}) writes Buildx caches on pull_request in a push+pull_request workflow. Gate 'cache-to' on \"github.event_name == 'push' && github.ref == 'refs/heads/main'\".")
          fi
        fi
      fi
    elif [ "$step_uses" = "./.github/actions/setup-bun-cached" ] || [ "$step_uses" = "./.github/actions/setup-dotnet-cached" ]; then
      if ! is_pr_only_if "$step_if" && ! is_non_pr_if "$step_if"; then
        if [ "$step_has_read_only_cache" -eq 0 ]; then
          job_findings+=("Job '${current_job}' (${step_label}) invokes '${step_uses}' without 'read-only-cache'. Set \"read-only-cache: \${{ github.event_name != 'pull_request' && 'true' || 'false' }}\" (or 'true') so default-branch caches are not poisoned.")
        elif ! is_safe_read_only_cache "$step_read_only_cache"; then
          job_findings+=("Job '${current_job}' (${step_label}) invokes '${step_uses}' with unsafe 'read-only-cache: ${step_read_only_cache}'. Set \"read-only-cache: \${{ github.event_name != 'pull_request' && 'true' || 'false' }}\" (or 'true') so default-branch caches are not poisoned.")
        fi
      fi
      if ! is_non_pr_if "$step_if"; then
        if [ "$step_has_read_only_cache" -eq 0 ]; then
          pr_workflow_findings+=("Job '${current_job}' (${step_label}) invokes '${step_uses}' without 'read-only-cache'. Set \"read-only-cache: \${{ github.event_name != 'push' || github.ref != 'refs/heads/main' }}\" (or 'true') so pull requests restore caches read-only.")
        elif ! is_pr_read_only_cache "$step_read_only_cache"; then
          pr_workflow_findings+=("Job '${current_job}' (${step_label}) invokes '${step_uses}' with 'read-only-cache: ${step_read_only_cache}', which allows cache writes on pull requests. Set \"read-only-cache: \${{ github.event_name != 'push' || github.ref != 'refs/heads/main' }}\" (or 'true').")
        fi
      fi
    elif [[ "$step_uses" == "actions/cache" || "$step_uses" == actions/cache@* || "$step_uses" == "actions/cache/save" || "$step_uses" == actions/cache/save@* ]]; then
      if ! is_pr_only_if "$step_if"; then
        job_findings+=("Job '${current_job}' (${step_label}) invokes '${step_uses}' without gating on \"github.event_name == 'pull_request'\". Gate it with \"if: github.event_name == 'pull_request'\" (and use 'actions/cache/restore' for non-pull_request runs) so default-branch caches are not poisoned.")
      fi
      if [[ "$step_uses" == "actions/cache" || "$step_uses" == actions/cache@* ]]; then
        if ! is_non_pr_if "$step_if"; then
          if [ -z "$step_if" ]; then
            pr_workflow_findings+=("Job '${current_job}' (${step_label}) invokes ungated 'actions/cache' in a pull_request workflow. Gate writes with \"if: github.event_name == 'push' && github.ref == 'refs/heads/main'\" and pair with 'actions/cache/restore' for non-main runs.")
          else
            pr_push_only_cache_findings+=("Job '${current_job}' (${step_label}) invokes 'actions/cache' with 'if: ${step_if}' in a push+pull_request workflow. Gate writes with \"if: github.event_name == 'push' && github.ref == 'refs/heads/main'\" and pair with 'actions/cache/restore' for non-main runs.")
          fi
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
    step_has_read_only_cache=0
    step_read_only_cache=""
    step_has_cache=0
    step_cache=""
    step_has_cache_disabled=0
    step_cache_disabled=""
    step_has_cache_read_only=0
    step_cache_read_only=""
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
            if [[ "$no_comment" =~ ^steps:[[:space:]]*$ ]]; then
              in_steps=1
              step_indent=-1
            elif [[ "$no_comment" =~ :[[:space:]]*[\|\>][+-]?[0-9]*$ ]]; then
              in_block_scalar=1
              block_scalar_indent="$indent"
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
                  record_step_entry "$key" "$val" "$indent"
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
                      if [ "$key" = "cache-to" ] || [ "$key" = "cache" ] || [ "$key" = "cache-disabled" ] || [ "$key" = "cache-read-only" ]; then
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
    if [ "$triggers_push" -eq 1 ]; then
      if [ "${#pr_push_only_cache_findings[@]}" -gt 0 ]; then
        for msg in "${pr_push_only_cache_findings[@]}"; do
          echo "::error file=${rel}::Workflow triggers on pull_request: ${msg}"
        done
        file_fail=1
      fi
      if [ "${#pr_push_only_buildx_findings[@]}" -gt 0 ]; then
        for msg in "${pr_push_only_buildx_findings[@]}"; do
          echo "::error file=${rel}::Workflow triggers on pull_request: ${msg}"
        done
        file_fail=1
      fi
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
echo "  - checked ${checked_files} workflows (${checked_pr_jobs} PR-checkout jobs under workflow_dispatch/pull_request_target, ${checked_pr_workflows} pull_request workflows): all Buildx, Bun, .NET, pip, actions/cache, setup-action, and Gradle caches are isolated and gated"
