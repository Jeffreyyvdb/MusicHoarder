#!/usr/bin/env bash
#
# Guards Looping and Release verify jobs against drifting from main CI's gates.
#
# Main CI runs `frontend/scripts/ci-checks.sh` (lint, check, test, and the production
# build plus layout/library manifests) and excludes advisory `MusicHoarder.Api.Tests.Invariants`
# from its required `dotnet test` step. Looping verify used to run only
# `bun run check|lint|test`, and release.yml used to run unfiltered `dotnet test`,
# risking release timeouts on advisory invariant checks. PR #1527 realigned the
# Looping .NET command with main CI; this check keeps both Looping and Release in sync.
#
# Usage:
#   bash scripts/check-looping-verify-parity.sh [looping.yml] [ci.yml] [looping-apply-verification.sh] [release.yml] [dotnet-test-shard.sh]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
LOOPING_FILE="${1:-$ROOT/.github/workflows/looping.yml}"
CI_FILE="${2:-$ROOT/.github/workflows/ci.yml}"
APPLY_FILE="${3:-$ROOT/scripts/looping-apply-verification.sh}"
RELEASE_FILE="${4:-$ROOT/.github/workflows/release.yml}"
SHARD_FILE="${5:-$ROOT/scripts/dotnet-test-shard.sh}"

FRONTEND_CI_CMD='bash frontend/scripts/ci-checks.sh'
DOTNET_TEST_PROJ='MusicHoarder.Api.Tests/MusicHoarder.Api.Tests.csproj'
DOTNET_INVARIANT_FILTER='--filter "FullyQualifiedName!~MusicHoarder.Api.Tests.Invariants"'
DOTNET_INVARIANT_FILTER_ESCAPED='--filter \"FullyQualifiedName!~MusicHoarder.Api.Tests.Invariants\"'

if [ ! -f "$LOOPING_FILE" ] || [ ! -f "$CI_FILE" ] || [ ! -f "$APPLY_FILE" ] || [ ! -f "$RELEASE_FILE" ]; then
  echo "::error::Looping/release verify parity inputs are missing."
  exit 1
fi

if ! grep -Fq 'run: scripts/ci-checks.sh' "$CI_FILE"; then
  echo "::error::$CI_FILE no longer runs frontend/scripts/ci-checks.sh; update this check with the new CI command."
  exit 1
fi

if ! grep -Fq "run_check \"${FRONTEND_CI_CMD}\" ${FRONTEND_CI_CMD}" "$LOOPING_FILE"; then
  echo "::error::Looping verify must run \`${FRONTEND_CI_CMD}\`, the same frontend gate as ci.yml."
  echo "A frontend patch that fails the production build or the layout/library manifests must fail Looping verify too."
  exit 1
fi

if grep -Eq 'run_check "bun --cwd frontend run (check|lint|test)"' "$LOOPING_FILE"; then
  echo "::error::Looping verify still runs the old frontend check/lint/test trio. Use \`${FRONTEND_CI_CMD}\` only."
  exit 1
fi

if ! grep -Fq "\"${FRONTEND_CI_CMD}\"" "$APPLY_FILE"; then
  echo "::error::$APPLY_FILE allowed_checks must include \"${FRONTEND_CI_CMD}\"."
  exit 1
fi

if grep -Eq '"bun --cwd frontend run (check|lint|test)"' "$APPLY_FILE"; then
  echo "::error::$APPLY_FILE still allowlists the old frontend check/lint/test commands."
  exit 1
fi

# Extract logical `run:` commands from a workflow file (flattening folded/literal YAML blocks)
# and emit those that invoke `dotnet test` against the API test project.
extract_workflow_dotnet_test_runs() {
  local workflow_file="$1"
  awk -v proj="$DOTNET_TEST_PROJ" '
    function flush_cmd() {
      if (in_run && cmd ~ /dotnet test/ && index(cmd, proj) > 0) {
        print cmd
      }
      in_run = 0
      cmd = ""
      run_indent = -1
    }
    {
      line = $0
      match(line, /^[[:space:]]*/)
      indent = RLENGTH
      trimmed = substr(line, indent + 1)

      if (in_run) {
        if (trimmed == "" || indent > run_indent) {
          if (trimmed != "" && substr(trimmed, 1, 1) != "#") {
            cmd = (cmd == "" ? trimmed : cmd " " trimmed)
          }
          next
        }
        flush_cmd()
      }

      if (trimmed ~ /^run:[[:space:]]*/) {
        val = trimmed
        sub(/^run:[[:space:]]*/, "", val)
        if (val ~ /^[>|][-+]?[[:space:]]*$/) {
          in_run = 1
          run_indent = indent
          cmd = ""
        } else if (val ~ /dotnet test/ && index(val, proj) > 0) {
          print val
        }
      }
    }
    END { flush_cmd() }
  ' "$workflow_file"
}

ci_excludes_invariants() {
  if grep -Fq -- "$DOTNET_INVARIANT_FILTER" "$CI_FILE"; then
    return 0
  fi

  if grep -Fq 'bash scripts/dotnet-test-shard.sh' "$CI_FILE" && [ -f "$SHARD_FILE" ]; then
    local shard1_filter shard2_filter
    shard1_filter="$(bash "$SHARD_FILE" 1 --print-filter)"
    shard2_filter="$(bash "$SHARD_FILE" 2 --print-filter)"
    if [[ "$shard1_filter" != *"MusicHoarder.Api.Tests.Invariants."* ]] \
      && [[ "$shard2_filter" == *"FullyQualifiedName!~MusicHoarder.Api.Tests.Invariants."* ]]; then
      return 0
    fi
  fi

  return 1
}

if ! ci_excludes_invariants; then
  echo "::error::$CI_FILE no longer excludes MusicHoarder.Api.Tests.Invariants (via ${DOTNET_INVARIANT_FILTER} or scripts/dotnet-test-shard.sh); update this parity check."
  exit 1
fi

release_dotnet_runs="$(extract_workflow_dotnet_test_runs "$RELEASE_FILE")"
if [ -z "$release_dotnet_runs" ]; then
  echo "::error::$RELEASE_FILE no longer runs \`dotnet test ${DOTNET_TEST_PROJ}\`; update this parity check."
  exit 1
fi
while IFS= read -r cmd; do
  [ -n "$cmd" ] || continue
  if [[ "$cmd" != *"$DOTNET_INVARIANT_FILTER"* ]]; then
    echo "::error::$RELEASE_FILE runs \`dotnet test\` without \`${DOTNET_INVARIANT_FILTER}\`, which executes advisory invariant tests during release verify."
    exit 1
  fi
done <<< "$release_dotnet_runs"

looping_dotnet_lines="$(awk -v proj="$DOTNET_TEST_PROJ" '
  /^[[:space:]]*#/ { next }
  /dotnet test/ && index($0, proj) > 0 { print }
' "$LOOPING_FILE")"
if [ -z "$looping_dotnet_lines" ]; then
  echo "::error::$LOOPING_FILE no longer runs \`dotnet test ${DOTNET_TEST_PROJ}\`; update this parity check."
  exit 1
fi
while IFS= read -r line; do
  [ -n "$line" ] || continue
  if [[ "$line" != *"$DOTNET_INVARIANT_FILTER"* ]]; then
    echo "::error::$LOOPING_FILE runs \`dotnet test\` without \`${DOTNET_INVARIANT_FILTER}\`, drifting from ci.yml."
    exit 1
  fi
done <<< "$looping_dotnet_lines"

if ! grep -Fq -- "$DOTNET_INVARIANT_FILTER_ESCAPED" "$APPLY_FILE"; then
  echo "::error::$APPLY_FILE allowed_checks must include \`${DOTNET_INVARIANT_FILTER}\` on the dotnet test command."
  exit 1
fi

echo "Looping frontend verify matches ci.yml (${FRONTEND_CI_CMD})."
echo "Release and Looping .NET verify match ci.yml (${DOTNET_INVARIANT_FILTER})."
