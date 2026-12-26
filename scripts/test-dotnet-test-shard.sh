#!/usr/bin/env bash
# Regression tests for scripts/dotnet-test-shard.sh.
#
# Verifies that:
#   - Invalid arguments are rejected with exit code 2 and usage output.
#   - Shard 1 and Shard 2 filters are syntactically valid, disjoint, and exhaustive
#     over all non-Invariants test namespaces in MusicHoarder.Api.Tests/.
#   - Both shards exclude MusicHoarder.Api.Tests.Invariants.
#   - Prefix-similar namespaces (e.g. <Shard1Ns>Extra) do not falsely match Shard 1.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SHARD_SCRIPT="$ROOT/scripts/dotnet-test-shard.sh"
TEST_DIR="$ROOT/MusicHoarder.Api.Tests"

passed=0
failed=0
# shellcheck source=scripts/lib/test-cases.sh
# shellcheck disable=SC1091
source "$ROOT/scripts/lib/test-cases.sh"

run_case() {
  local name="$1"
  local expected_exit="$2"
  local expected_text="$3"
  shift 3
  local before=$failed

  run_expect "$name" "$expected_exit" "$expected_text" "$@"
  if [[ "$failed" -eq "$before" ]]; then
    echo "PASS [$name]"
  fi
}

# 1. Invalid arguments must fail with exit code 2.
run_case "no-args" 2 "usage:" bash "$SHARD_SCRIPT"
run_case "shard-0" 2 "usage:" bash "$SHARD_SCRIPT" 0 --print-filter
run_case "shard-3" 2 "usage:" bash "$SHARD_SCRIPT" 3 --print-filter
run_case "shard-non-numeric" 2 "usage:" bash "$SHARD_SCRIPT" abc --print-filter
run_case "invalid-flag" 2 "usage:" bash "$SHARD_SCRIPT" 1 --bogus
run_case "extra-arg" 2 "usage:" bash "$SHARD_SCRIPT" 1 --print-filter extra

# 2. Valid --print-filter calls must succeed.
shard1_filter="$(bash "$SHARD_SCRIPT" 1 --print-filter)"
shard2_filter="$(bash "$SHARD_SCRIPT" 2 --print-filter)"

# 3. Validate filter syntax, disjointness, exhaustiveness, Invariants exclusion,
#    and prefix-collision safety against all test namespaces in MusicHoarder.Api.Tests/.
run_case "filters-disjoint-exhaustive-and-exclude-invariants" 0 "verified" \
  python3 - "$TEST_DIR" "$shard1_filter" "$shard2_filter" <<'PY'
import os
import re
import sys

test_dir, f1, f2 = sys.argv[1:]
prefix = "MusicHoarder.Api.Tests."

if not f1 or not f2:
    raise SystemExit("Shard filters must be non-empty.")

# Parse Shard 1 filter: FullyQualifiedName~MusicHoarder.Api.Tests.<Ns>. joined by |
s1_terms = f1.split("|")
s1_re = re.compile(r"^FullyQualifiedName~MusicHoarder\.Api\.Tests\.([A-Za-z0-9_]+)\.$")
s1_namespaces = []
for term in s1_terms:
    m = s1_re.match(term)
    if not m:
        raise SystemExit(f"Invalid Shard 1 filter clause: {term!r}")
    s1_namespaces.append(m.group(1))

if len(s1_namespaces) != len(set(s1_namespaces)):
    raise SystemExit(f"Duplicate namespace in Shard 1 filter: {s1_namespaces}")
if "Invariants" in s1_namespaces:
    raise SystemExit("Shard 1 filter must not include Invariants.")

# Parse Shard 2 filter: FullyQualifiedName!~MusicHoarder.Api.Tests.<Ns>. joined by &
s2_terms = f2.split("&")
s2_re = re.compile(r"^FullyQualifiedName!~MusicHoarder\.Api\.Tests\.([A-Za-z0-9_]+)\.$")
s2_excluded = []
for term in s2_terms:
    m = s2_re.match(term)
    if not m:
        raise SystemExit(f"Invalid Shard 2 filter clause: {term!r}")
    s2_excluded.append(m.group(1))

if len(s2_excluded) != len(set(s2_excluded)):
    raise SystemExit(f"Duplicate exclusion in Shard 2 filter: {s2_excluded}")
if "Invariants" not in s2_excluded:
    raise SystemExit("Shard 2 filter must explicitly exclude MusicHoarder.Api.Tests.Invariants.")

expected_s2_excluded = set(s1_namespaces) | {"Invariants"}
if set(s2_excluded) != expected_s2_excluded:
    raise SystemExit(
        f"Shard 2 exclusions {sorted(s2_excluded)} do not match "
        f"Shard 1 + Invariants {sorted(expected_s2_excluded)}"
    )

# Evaluate dotnet test --filter semantics (~ substring match, !~ negated substring match)
def matches_shard1(fqn: str) -> bool:
    return any((prefix + ns + ".") in fqn for ns in s1_namespaces)

def matches_shard2(fqn: str) -> bool:
    return all((prefix + ns + ".") not in fqn for ns in s2_excluded)

# Discover all namespaces containing tests in MusicHoarder.Api.Tests/
test_attr_re = re.compile(r"\[(?:Fact|Theory|PostgresFact|PostgresTheory)\b")
ns_re = re.compile(r"^\s*namespace\s+([A-Za-z0-9_.]+)", re.MULTILINE)

discovered_namespaces = set()
top_level_namespaces = set()

for dirpath, dirnames, filenames in os.walk(test_dir):
    dirnames[:] = [d for d in dirnames if d not in ("bin", "obj")]
    for filename in filenames:
        if not filename.endswith(".cs"):
            continue
        path = os.path.join(dirpath, filename)
        with open(path, encoding="utf-8") as fh:
            content = fh.read()
        if not test_attr_re.search(content):
            continue
        m = ns_re.search(content)
        if not m:
            raise SystemExit(f"Test file without namespace declaration: {path}")
        ns = m.group(1)
        if not ns.startswith(prefix):
            raise SystemExit(f"Test namespace outside {prefix}: {ns} ({path})")
        top = ns[len(prefix):].split(".")[0]
        if not top:
            raise SystemExit(f"Test file in root {prefix} namespace is not shardable: {path}")
        discovered_namespaces.add(ns)
        top_level_namespaces.add(top)

if not discovered_namespaces:
    raise SystemExit(f"No test namespaces discovered under {test_dir}")

# Every namespace configured in SHARD_1 must exist in the test project.
missing_s1 = [ns for ns in s1_namespaces if ns not in top_level_namespaces]
if missing_s1:
    raise SystemExit(f"SHARD_1 references unknown test namespaces: {missing_s1}")

non_invariant_count = 0
invariant_count = 0

for ns in sorted(discovered_namespaces):
    sample_fqn = f"{ns}.SampleTestClass.SampleTestMethod"
    in_s1 = matches_shard1(sample_fqn)
    in_s2 = matches_shard2(sample_fqn)
    is_invariant = ns == "MusicHoarder.Api.Tests.Invariants" or ns.startswith("MusicHoarder.Api.Tests.Invariants.")
    if is_invariant:
        invariant_count += 1
        if in_s1 or in_s2:
            raise SystemExit(f"Invariants namespace matched a shard (s1={in_s1}, s2={in_s2}): {ns}")
    else:
        non_invariant_count += 1
        if in_s1 and in_s2:
            raise SystemExit(f"Namespace matched BOTH shards: {ns}")
        if not in_s1 and not in_s2:
            raise SystemExit(f"Namespace matched NEITHER shard: {ns}")

if non_invariant_count == 0 or invariant_count == 0:
    raise SystemExit(
        f"Expected both non-Invariants ({non_invariant_count}) and Invariants ({invariant_count}) namespaces"
    )

# Prefix-collision check: <Shard1Ns>Extra must land in Shard 2, not Shard 1.
for ns in s1_namespaces:
    collision_fqn = f"{prefix}{ns}Extra.CollisionTests.Method"
    if matches_shard1(collision_fqn) or not matches_shard2(collision_fqn):
        raise SystemExit(f"Prefix collision detected for {ns}: {collision_fqn}")

print(
    f"verified {non_invariant_count} non-Invariants namespaces "
    f"(shard1={len(s1_namespaces)} top-level, excluded {invariant_count} Invariants namespaces)"
)
PY

echo
echo "passed=${passed} failed=${failed}"
if [ "$failed" -ne 0 ]; then
  exit 1
fi
