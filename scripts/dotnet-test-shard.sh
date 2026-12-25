#!/usr/bin/env bash
#
# Runs one shard of the API tests that CI's `dotnet` check covers (all but the Invariants namespace,
# which has its own job). The build must exist already: this passes --no-build.
#
# Shard 1 names the test namespaces it takes, and shard 2 takes whatever is not named.
# So every test runs in exactly one shard, and a new namespace needs no change here. Add or
# remove a name when one shard has grown much slower than the other.
#
# Usage:
#   bash scripts/dotnet-test-shard.sh <1|2> [--print-filter]
set -euo pipefail

SHARD_1=(Persistence Playlists Endpoints Download)

prefix=MusicHoarder.Api.Tests

# join <operator> <separator> <namespace...>. The dot after each name keeps `Auth` from matching `AuthX`.
join() {
  local operator="$1" separator="$2" filter="" name
  shift 2
  for name in "$@"; do
    filter+="${filter:+$separator}FullyQualifiedName${operator}${prefix}.${name}."
  done
  printf '%s' "$filter"
}

case "${1:-}" in
  1) filter="$(join '~' '|' "${SHARD_1[@]}")" ;;
  2) filter="$(join '!~' '&' "${SHARD_1[@]}" Invariants)" ;;
  *)
    echo "usage: $0 <1|2> [--print-filter]" >&2
    exit 2
    ;;
esac

if [ "${2:-}" = --print-filter ]; then
  printf '%s\n' "$filter"
  exit 0
fi

cd "$(dirname "${BASH_SOURCE[0]}")/.."
# Twice the runner's four cores: a test waiting on Postgres or a timer still holds its slot.
exec dotnet test MusicHoarder.Api.Tests/MusicHoarder.Api.Tests.csproj --no-build -c Release \
  --verbosity normal --filter "$filter" -- xUnit.MaxParallelThreads=8
