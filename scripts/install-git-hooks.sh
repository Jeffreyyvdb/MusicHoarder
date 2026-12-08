#!/usr/bin/env bash
# Configure this repository to use the versioned git hooks in .githooks/.
# Idempotent and safe to run from `bun install`, MSBuild (Directory.Build.props), or manually.
set -euo pipefail

[[ ${CI:-} == "true" ]] && exit 0
command -v git >/dev/null 2>&1 || exit 0

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
git -C "$ROOT" rev-parse --is-inside-work-tree >/dev/null 2>&1 || exit 0

if [[ -d "$ROOT/.githooks" ]]; then
  for hook in "$ROOT/.githooks"/*; do
    [[ -f $hook && ! -x $hook ]] && chmod +x "$hook"
  done
fi

current_hooks_path=$(git -C "$ROOT" config --local --get core.hooksPath 2>/dev/null || true)
if [[ $current_hooks_path != ".githooks" ]]; then
  # Parallel MSBuild targets may race on .git/config.lock; re-check before failing.
  if ! git -C "$ROOT" config core.hooksPath .githooks 2>/dev/null; then
    current_hooks_path=$(git -C "$ROOT" config --local --get core.hooksPath 2>/dev/null || true)
    [[ $current_hooks_path == ".githooks" ]] || git -C "$ROOT" config core.hooksPath .githooks
  fi
fi
