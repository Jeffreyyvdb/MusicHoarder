#!/usr/bin/env bash
# The frontend's lint, type check, unit tests and production build, staged for CI (ci.yml,
# release.yml). The build is here so a PR that breaks it fails before the weekly release.
#
# Execution is split into three stages to avoid CPU contention on 4-core runners (running vitest
# alongside oxlint, svelte-check, and vite build starved workers past the 5000ms test timeout):
#   1. lint and check run side by side after a single upfront `svelte-kit sync` (both read
#      .svelte-kit/ without writing it).
#   2. test (`vitest run`) runs alone so worker forks get uncontended CPU.
#   3. build (`vite build` plus layout/library manifest checks) runs last.
# Each log is printed whole once all stages end, so outputs never interleave, and every stage
# failure is reported before exiting non-zero.
#
# Only one process may write .svelte-kit/ at a time. `svelte-kit sync` rewrites its generated
# files on every run (SvelteKit 3.2 rewrites every route's $types.d.ts), and a sync or a type
# check that reads a file another sync is halfway through writing fails with "Unexpected end of
# JSON input" or a missing ./$types: a red that depends on timing. So this script syncs once, runs
# lint, check and test from their package.json commands with their own sync taken out, and runs
# the build — whose Vite plugin syncs on its own — only after lint, check, and test have finished.
# vitest.config.ts also loads no SvelteKit plugin, so vitest never reads or writes .svelte-kit/.
set -uo pipefail
cd "$(dirname "$0")/.." || exit 1

echo "Runner: $(nproc) cores, $(free -g | awk '/^Mem:/ { print $2 }') GB memory"

bunx svelte-kit sync || exit 1

# A package.json script with its `svelte-kit sync` steps removed.
without_sync() {
  bun -e '
    const script = require("./package.json").scripts[process.argv[1]];
    const command = script.replaceAll("svelte-kit sync && ", "");
    if (command.includes("svelte-kit sync")) throw new Error("cannot take the sync out of: " + script);
    console.log(command);
  ' "$1"
}

logs=$(mktemp -d)
trap 'rm -rf "$logs"' EXIT
names=(lint check test build)
declare -A pids status

run() {
  local name=$1
  shift
  (
    start=$SECONDS
    "$@" >"$logs/$name.log" 2>&1
    code=$?
    echo "$name: exit $code after $((SECONDS - start))s" >"$logs/$name.summary"
    exit "$code"
  ) &
  pids[$name]=$!
}

for name in lint check; do
  command=$(without_sync "$name") || exit 1
  run "$name" env PATH="$PWD/node_modules/.bin:$PATH" bash -c "$command"
done
for name in lint check; do
  wait "${pids[$name]}"
  status[$name]=$?
done

command=$(without_sync test) || exit 1
run test env PATH="$PWD/node_modules/.bin:$PATH" bash -c "$command"
wait "${pids[test]}"
status[test]=$?

run build bash -c 'bun run build && bun scripts/check-layout-manifest.mjs && bun scripts/check-library-manifest.mjs'
wait "${pids[build]}"
status[build]=$?

failed=()
for name in "${names[@]}"; do
  if ((status[$name] == 0)); then
    echo "::group::$(cat "$logs/$name.summary")"
    cat "$logs/$name.log"
    echo "::endgroup::"
  else
    failed+=("$name")
    echo "::error title=frontend $name::$(cat "$logs/$name.summary")"
    cat "$logs/$name.log"
  fi
done

for name in "${names[@]}"; do cat "$logs/$name.summary"; done
[ ${#failed[@]} -eq 0 ]
