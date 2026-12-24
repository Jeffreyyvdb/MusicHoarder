#!/usr/bin/env bash
#
# Guards Looping verify against drifting from main CI's frontend gate.
#
# Main CI runs `frontend/scripts/ci-checks.sh` (lint, check, test, and the production
# build plus layout/library manifests). Looping verify used to run only
# `bun run check|lint|test`, so a patch that broke the build could still open a
# draft PR. PR #1527 already had to realign the .NET command with main CI.
#
# Usage:
#   bash scripts/check-looping-verify-parity.sh [looping.yml] [ci.yml] [looping-apply-verification.sh]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
LOOPING_FILE="${1:-$ROOT/.github/workflows/looping.yml}"
CI_FILE="${2:-$ROOT/.github/workflows/ci.yml}"
APPLY_FILE="${3:-$ROOT/scripts/looping-apply-verification.sh}"

FRONTEND_CI_CMD='bash frontend/scripts/ci-checks.sh'

if [ ! -f "$LOOPING_FILE" ] || [ ! -f "$CI_FILE" ] || [ ! -f "$APPLY_FILE" ]; then
  echo "::error::Looping verify parity inputs are missing."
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

echo "Looping frontend verify matches ci.yml (${FRONTEND_CI_CMD})."
