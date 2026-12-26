#!/usr/bin/env bash
#
# Waits for and verifies that all required CI checks on a Dependabot PR head commit have completed
# with `success` before enabling auto-merge or merging.
#
# Why this exists:
#   Live GitHub ruleset 16612368 on `main` may lag behind `.github/rulesets/main.json` (for example,
#   requiring only `dotnet` and `frontend` instead of `ci-gate` and `conventional-commit`). Enabling
#   auto-merge immediately on `pull_request` would allow GitHub to merge a Dependabot PR before
#   `docker-build (frontend)`, `docker-builds-gate`, `ci-gate`, `conventional-commit`, or other
#   required CI jobs finish or pass.
#
# Behavior:
#   - Reads required check contexts from `.github/rulesets/main.json` (`ci-gate`,
#     `conventional-commit`) and combines them with the full required CI job list from `ci.yml`
#     (`compose-drift`, `workflow-permissions`, `shell-and-workflow-lint`, `dotnet`, `frontend`,
#     `spotiflac`, `perf`, `docker-builds-gate`).
#   - Selects the latest check run (highest `id`) per check name to handle re-runs.
#   - Fails fast (exit 1) if:
#       * Any required check finishes with a conclusion other than `success` (including `skipped`,
#         `neutral`, `cancelled`, `timed_out`, `failure`, `action_required`, `stale`).
#       * Any non-advisory check run on the commit finishes with `failure`, `timed_out`,
#         `cancelled`, or `action_required` (advisory jobs `invariants` and `z3-invariants`, plus
#         the self-check `auto-merge` / `Dependabot auto-merge`, are excluded).
#       * Any commit status on the commit has `state` in `failure` or `error`.
#       * The PR is closed, converted to draft, or its head SHA changed.
#   - Exits 0 once every required check is `completed` with `conclusion == "success"`.
#   - Exits 2 if required checks are still pending in `--once` mode or after `--timeout-seconds`.
#
# Usage:
#   bash scripts/dependabot-wait-for-ci.sh \
#     --repo Jeffreyyvdb/MusicHoarder \
#     --sha <head-sha> \
#     [--pr-number <num>] \
#     [--ruleset-file .github/rulesets/main.json] \
#     [--timeout-seconds 1500] \
#     [--interval-seconds 30] \
#     [--once] \
#     [--check-runs-file <json>] [--statuses-file <json>] [--pr-file <json>]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
REPO=""
SHA=""
PR_NUMBER=""
RULESET_FILE="$ROOT/.github/rulesets/main.json"
TIMEOUT_SECONDS=1500
INTERVAL_SECONDS=30
ONCE=0
CHECK_RUNS_FILE=""
STATUSES_FILE=""
PR_FILE=""

while [ "$#" -gt 0 ]; do
  case "$1" in
    --repo)
      REPO="$2"
      shift 2
      ;;
    --sha)
      SHA="$2"
      shift 2
      ;;
    --pr-number)
      PR_NUMBER="$2"
      shift 2
      ;;
    --ruleset-file)
      RULESET_FILE="$2"
      shift 2
      ;;
    --timeout-seconds)
      TIMEOUT_SECONDS="$2"
      shift 2
      ;;
    --interval-seconds)
      INTERVAL_SECONDS="$2"
      shift 2
      ;;
    --once)
      ONCE=1
      shift
      ;;
    --check-runs-file)
      CHECK_RUNS_FILE="$2"
      shift 2
      ;;
    --statuses-file)
      STATUSES_FILE="$2"
      shift 2
      ;;
    --pr-file)
      PR_FILE="$2"
      shift 2
      ;;
    -h|--help)
      sed -n '2,40p' "$0"
      exit 0
      ;;
    *)
      echo "error: unknown argument '$1'" >&2
      exit 2
      ;;
  esac
done

if ! command -v jq >/dev/null 2>&1; then
  echo "error: jq is required on PATH" >&2
  exit 1
fi

if [ -z "$CHECK_RUNS_FILE" ]; then
  if ! command -v gh >/dev/null 2>&1; then
    echo "error: gh (GitHub CLI) is required on PATH" >&2
    exit 1
  fi
  if [ -z "$REPO" ] || [ -z "$SHA" ]; then
    echo "error: --repo and --sha are required when querying GitHub API" >&2
    exit 2
  fi
fi

# Baseline required CI jobs from .github/workflows/ci.yml (`ci-gate.needs`), plus any required
# status checks declared in .github/rulesets/main.json (`ci-gate`, `conventional-commit`).
REQUIRED_CHECKS_JSON='[
  "ci-gate",
  "conventional-commit",
  "compose-drift",
  "workflow-permissions",
  "shell-and-workflow-lint",
  "dotnet",
  "frontend",
  "spotiflac",
  "perf",
  "docker-builds-gate",
  "semantic-release-dry-run-gate"
]'

if [ -f "$RULESET_FILE" ]; then
  ruleset_checks="$(jq -c '[.rules[]? | select(.type == "required_status_checks") | .parameters.required_status_checks[]?.context]' "$RULESET_FILE")"
  REQUIRED_CHECKS_JSON="$(jq -cn --argjson base "$REQUIRED_CHECKS_JSON" --argjson rs "$ruleset_checks" '($base + $rs) | unique')"
fi

# Checks that are explicitly advisory (`continue-on-error: true` in ci.yml) or represent this
# workflow's own currently-running check.
IGNORED_CHECK_NAMES_JSON='["auto-merge", "Dependabot auto-merge", "invariants", "z3-invariants"]'

fetch_pr_json() {
  if [ -n "$PR_FILE" ]; then
    cat "$PR_FILE"
  elif [ -n "$PR_NUMBER" ] && [ -n "$REPO" ]; then
    gh api \
      -H "Accept: application/vnd.github+json" \
      -H "X-GitHub-Api-Version: 2022-11-28" \
      "repos/${REPO}/pulls/${PR_NUMBER}"
  else
    printf '{}'
  fi
}

fetch_check_runs_json() {
  if [ -n "$CHECK_RUNS_FILE" ]; then
    cat "$CHECK_RUNS_FILE"
  else
    gh api --paginate --slurp \
      -H "Accept: application/vnd.github+json" \
      -H "X-GitHub-Api-Version: 2022-11-28" \
      "repos/${REPO}/commits/${SHA}/check-runs?per_page=100" \
      | jq '{check_runs: ([.[].check_runs[]] // [])}'
  fi
}

fetch_statuses_json() {
  if [ -n "$STATUSES_FILE" ]; then
    cat "$STATUSES_FILE"
  elif [ -n "$CHECK_RUNS_FILE" ]; then
    printf '{"statuses":[]}'
  else
    gh api \
      -H "Accept: application/vnd.github+json" \
      -H "X-GitHub-Api-Version: 2022-11-28" \
      "repos/${REPO}/commits/${SHA}/status"
  fi
}

# Evaluates a single snapshot.
# Prints a status line and returns:
#   0 = all required checks passed and no failures detected
#   1 = hard failure (fail fast)
#   2 = still waiting for required checks
evaluate_once() {
  local pr_json checks_json statuses_json
  local pr_state pr_draft pr_head_sha
  local eval_json verdict message

  if ! pr_json="$(fetch_pr_json)"; then
    echo "Could not read the pull request; trying again"
    return 2
  fi
  if [ -n "$pr_json" ] && [ "$pr_json" != "{}" ]; then
    pr_state="$(jq -r '.state // ""' <<< "$pr_json")"
    pr_draft="$(jq -r '.draft // false' <<< "$pr_json")"
    pr_head_sha="$(jq -r '.head.sha // ""' <<< "$pr_json")"

    if [ -n "$pr_state" ] && [ "$pr_state" != "open" ]; then
      echo "::error::Pull request is no longer open (state: ${pr_state}); aborting auto-merge."
      return 1
    fi
    if [ "$pr_draft" = "true" ]; then
      echo "::error::Pull request was converted to draft; aborting auto-merge."
      return 1
    fi
    if [ -n "$SHA" ] && [ -n "$pr_head_sha" ] && [ "$pr_head_sha" != "$SHA" ]; then
      echo "::error::Pull request head SHA changed from ${SHA} to ${pr_head_sha}; aborting stale auto-merge run."
      return 1
    fi
  fi

  if ! checks_json="$(fetch_check_runs_json)" || ! statuses_json="$(fetch_statuses_json)"; then
    echo "Could not read the CI checks; trying again"
    return 2
  fi

  eval_json="$(jq -n \
    --argjson required "$REQUIRED_CHECKS_JSON" \
    --argjson ignored "$IGNORED_CHECK_NAMES_JSON" \
    --argjson checks "$checks_json" \
    --argjson statuses "$statuses_json" '
    # Keep the latest check run (highest id) for each check name.
    (($checks.check_runs // [])
      | sort_by(.id // 0)
      | reduce .[] as $cr ({}; .[$cr.name] = $cr)) as $latest |

    # Check every required check.
    ($required | map(
      . as $name |
      ($latest[$name] // null) as $cr |
      if $cr == null then
        {name: $name, state: "missing"}
      elif ($cr.status // "") != "completed" then
        {name: $name, state: "pending", detail: ($cr.status // "unknown")}
      elif ($cr.conclusion // "") == "success" then
        {name: $name, state: "passed"}
      else
        {name: $name, state: "failed", detail: ($cr.conclusion // "unknown")}
      end
    )) as $req_results |

    ($req_results | map(select(.state == "failed"))) as $req_failed |
    ($req_results | map(select(.state == "missing" or .state == "pending"))) as $req_pending |

    # Check all other non-advisory check runs for failures.
    ($latest
      | to_entries
      | map(.value)
      | map(select(
          ((.name as $n | $ignored | index($n)) == null)
          and (.status == "completed")
          and ((.conclusion // "") | IN("failure", "timed_out", "cancelled", "action_required"))
        ))
      | map("\(.name) (\(.conclusion))")) as $other_failed |

    # Check commit statuses for failures/errors.
    (($statuses.statuses // [])
      | map(select((.state // "") | IN("failure", "error")))
      | map("\(.context // "status") (\(.state))")) as $status_failed |

    if ($req_failed | length) > 0 then
      {
        verdict: "fail",
        message: ("Required CI checks did not succeed: " + ($req_failed | map("\(.name) (\(.detail))") | join(", ")))
      }
    elif ($other_failed | length) > 0 then
      {
        verdict: "fail",
        message: ("Non-advisory CI checks failed: " + ($other_failed | join(", ")))
      }
    elif ($status_failed | length) > 0 then
      {
        verdict: "fail",
        message: ("Commit statuses failed: " + ($status_failed | join(", ")))
      }
    elif ($req_pending | length) > 0 then
      {
        verdict: "pending",
        message: ("Waiting for required CI checks: " + ($req_pending | map("\(.name) (\(.state))") | join(", ")))
      }
    else
      {
        verdict: "pass",
        message: ("All " + (($required | length) | tostring) + " required CI checks passed: " + ($required | join(", ")))
      }
    end
  ')"

  verdict="$(jq -r '.verdict' <<< "$eval_json")"
  message="$(jq -r '.message' <<< "$eval_json")"

  case "$verdict" in
    pass)
      echo "${message} ✓"
      return 0
      ;;
    fail)
      echo "::error::${message}"
      return 1
      ;;
    pending)
      echo "${message}"
      return 2
      ;;
    *)
      echo "::error::Unexpected CI gate verdict: ${verdict}"
      return 1
      ;;
  esac
}

start_ts="$(date +%s)"

while true; do
  status=0
  evaluate_once || status=$?

  if [ "$status" -eq 0 ]; then
    exit 0
  fi

  if [ "$status" -eq 1 ]; then
    exit 1
  fi

  if [ "$ONCE" -eq 1 ]; then
    exit 2
  fi

  now_ts="$(date +%s)"
  elapsed=$((now_ts - start_ts))
  if [ "$elapsed" -ge "$TIMEOUT_SECONDS" ]; then
    echo "::error::Timed out after ${elapsed}s waiting for required CI checks on ${SHA}."
    exit 2
  fi

  sleep "$INTERVAL_SECONDS"
done
