#!/usr/bin/env bash
# Regression tests for scripts/check-looping-verify-parity.sh.
#
# Verifies that:
#   - The live repo files (including release.yml) pass.
#   - The pre-fix Looping frontend trio fails, reproducing the hole left after #1527.
#   - A looping.yml that runs ci-checks.sh while the apply allowlist still names the
#     old commands fails.
#   - An unfiltered `dotnet test` command in release.yml fails.
#   - An unfiltered `dotnet test` command in looping.yml fails.
#   - A single-line filtered `dotnet test` command in release.yml passes.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CHECKER="$ROOT/scripts/check-looping-verify-parity.sh"
LIVE_LOOPING="$ROOT/.github/workflows/looping.yml"
LIVE_CI="$ROOT/.github/workflows/ci.yml"
LIVE_APPLY="$ROOT/scripts/looping-apply-verification.sh"
LIVE_RELEASE="$ROOT/.github/workflows/release.yml"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

passed=0
failed=0

run_case() {
  local name="$1"
  local expected_exit="$2"
  local expected_pattern="$3"
  local looping_file="$4"
  local ci_file="$5"
  local apply_file="$6"
  local release_file="$7"
  local output=""
  local status=0

  if output="$(bash "$CHECKER" "$looping_file" "$ci_file" "$apply_file" "$release_file" 2>&1)"; then
    status=0
  else
    status=$?
  fi

  if [[ "$status" -ne "$expected_exit" ]]; then
    echo "FAIL [$name]: expected exit ${expected_exit}, got ${status}" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi
  if [[ -n "$expected_pattern" ]] && ! grep -Eq "$expected_pattern" <<< "$output"; then
    echo "FAIL [$name]: output did not match /$expected_pattern/" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi
  echo "PASS [$name]"
  passed=$((passed + 1))
}

run_case "live-repo" 0 "Release and Looping \.NET verify match" "$LIVE_LOOPING" "$LIVE_CI" "$LIVE_APPLY" "$LIVE_RELEASE"

old_looping="$tmp_dir/looping-old.yml"
python3 - <<PY
from pathlib import Path
text = Path("$LIVE_LOOPING").read_text()
old = '''          if [[ "\$TOUCHED_FRONTEND" == "true" ]]; then
            run_check "bash frontend/scripts/ci-checks.sh" bash frontend/scripts/ci-checks.sh
          fi'''
new = '''          if [[ "\$TOUCHED_FRONTEND" == "true" ]]; then
            run_check "bun --cwd frontend run check" bun --cwd frontend run check
            run_check "bun --cwd frontend run lint" bun --cwd frontend run lint
            run_check "bun --cwd frontend run test" bun --cwd frontend run test
          fi'''
if old not in text:
    raise SystemExit('live looping.yml no longer has the ci-checks.sh frontend block')
Path("$old_looping").write_text(text.replace(old, new, 1))
PY
run_case "old-frontend-trio" 1 "same frontend gate as ci.yml" "$old_looping" "$LIVE_CI" "$LIVE_APPLY" "$LIVE_RELEASE"

old_apply="$tmp_dir/apply-old.sh"
python3 - <<PY
from pathlib import Path
text = Path("$LIVE_APPLY").read_text()
text = text.replace(
    '"bash frontend/scripts/ci-checks.sh"',
    '"bun --cwd frontend run check",\n    "bun --cwd frontend run lint",\n    "bun --cwd frontend run test"',
    1,
)
Path("$old_apply").write_text(text)
PY
run_case "apply-allowlist-old-commands" 1 "allowed_checks must include" "$LIVE_LOOPING" "$LIVE_CI" "$old_apply" "$LIVE_RELEASE"

unfiltered_release="$tmp_dir/release-unfiltered.yml"
python3 - <<PY
from pathlib import Path
text = Path("$LIVE_RELEASE").read_text()
old = '''      - name: API tests
        if: inputs.android_version == ''
        run: >-
          dotnet test MusicHoarder.Api.Tests/MusicHoarder.Api.Tests.csproj -c Release
          --filter "FullyQualifiedName!~MusicHoarder.Api.Tests.Invariants"'''
new = '''      - name: API tests
        if: inputs.android_version == ''
        run: dotnet test MusicHoarder.Api.Tests/MusicHoarder.Api.Tests.csproj -c Release'''
if old not in text:
    raise SystemExit('live release.yml no longer has the filtered API tests block')
Path("$unfiltered_release").write_text(text.replace(old, new, 1))
PY
run_case "release-unfiltered-dotnet" 1 "without .*FullyQualifiedName!~MusicHoarder\.Api\.Tests\.Invariants" "$LIVE_LOOPING" "$LIVE_CI" "$LIVE_APPLY" "$unfiltered_release"

single_line_release="$tmp_dir/release-single-line.yml"
python3 - <<PY
from pathlib import Path
text = Path("$LIVE_RELEASE").read_text()
old = '''      - name: API tests
        if: inputs.android_version == ''
        run: >-
          dotnet test MusicHoarder.Api.Tests/MusicHoarder.Api.Tests.csproj -c Release
          --filter "FullyQualifiedName!~MusicHoarder.Api.Tests.Invariants"'''
new = '''      - name: API tests
        if: inputs.android_version == ''
        run: dotnet test MusicHoarder.Api.Tests/MusicHoarder.Api.Tests.csproj -c Release --filter "FullyQualifiedName!~MusicHoarder.Api.Tests.Invariants"'''
if old not in text:
    raise SystemExit('live release.yml no longer has the filtered API tests block')
Path("$single_line_release").write_text(text.replace(old, new, 1))
PY
run_case "release-single-line-filtered-dotnet" 0 "Release and Looping \.NET verify match" "$LIVE_LOOPING" "$LIVE_CI" "$LIVE_APPLY" "$single_line_release"

unfiltered_looping="$tmp_dir/looping-unfiltered-dotnet.yml"
python3 - <<PY
from pathlib import Path
text = Path("$LIVE_LOOPING").read_text()
needle = ' --filter "FullyQualifiedName!~MusicHoarder.Api.Tests.Invariants"'
if needle not in text:
    raise SystemExit('live looping.yml no longer has the dotnet invariant filter')
Path("$unfiltered_looping").write_text(text.replace(needle, ''))
PY
run_case "looping-unfiltered-dotnet" 1 "without .*FullyQualifiedName!~MusicHoarder\.Api\.Tests\.Invariants" "$unfiltered_looping" "$LIVE_CI" "$LIVE_APPLY" "$LIVE_RELEASE"

ci_no_dotnet_exclusion="$tmp_dir/ci-no-dotnet-exclusion.yml"
python3 - <<PY
from pathlib import Path
text = Path("$LIVE_CI").read_text()
needle = 'bash scripts/dotnet-test-shard.sh'
if needle not in text:
    raise SystemExit('live ci.yml no longer calls scripts/dotnet-test-shard.sh')
Path("$ci_no_dotnet_exclusion").write_text(text.replace(needle, 'dotnet test MusicHoarder.Api.Tests/MusicHoarder.Api.Tests.csproj -c Release'))
PY
run_case "ci-missing-invariant-exclusion" 1 "no longer excludes MusicHoarder\.Api\.Tests\.Invariants" "$LIVE_LOOPING" "$ci_no_dotnet_exclusion" "$LIVE_APPLY" "$LIVE_RELEASE"

echo
echo "passed=${passed} failed=${failed}"
if [ "$failed" -ne 0 ]; then
  exit 1
fi
