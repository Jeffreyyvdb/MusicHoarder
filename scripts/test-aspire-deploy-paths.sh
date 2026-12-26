#!/usr/bin/env bash
# Regression tests for `scripts/check-aspire-deploy-paths.sh` and the Aspire deploy gate
# wiring in `.github/workflows/aspire-deploy.yml`.
#
# Verifies that:
#   - Non-deployable paths (CI, hooks, scripts, API tests, frontend tests/lint/editor/scripts,
#     sidecar tests/docs, docs, mobile, perf, invariants, AppHost preview) skip deploy (exit 1).
#   - Deployable runtime and build inputs trigger deploy (exit 0).
#   - `.github/workflows/aspire-deploy.yml` uses `--no-renames` and invokes
#     `scripts/check-aspire-deploy-paths.sh`.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CHECKER="$ROOT/scripts/check-aspire-deploy-paths.sh"
WORKFLOW="$ROOT/.github/workflows/aspire-deploy.yml"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

passed=0
failed=0

assert_paths() {
  local name="$1"
  local expected_exit="$2"
  shift 2
  local input_file="$tmp_dir/${name}.bin"
  local output=""
  local status=0

  : > "$input_file"
  local path
  for path in "$@"; do
    printf '%s\0' "$path" >> "$input_file"
  done

  if output="$(bash "$CHECKER" "$input_file" 2>&1)"; then
    status=0
  else
    status=$?
  fi

  if [[ "$status" -ne "$expected_exit" ]]; then
    echo "FAIL [$name]: expected exit ${expected_exit}, got ${status} (output: ${output})" >&2
    failed=$((failed + 1))
    return
  fi

  echo "PASS [$name]"
  passed=$((passed + 1))
}

assert_stdin_paths() {
  local name="$1"
  local expected_exit="$2"
  shift 2
  local output=""
  local status=0

  if output="$(printf '%s\0' "$@" | bash "$CHECKER" 2>&1)"; then
    status=0
  else
    status=$?
  fi

  if [[ "$status" -ne "$expected_exit" ]]; then
    echo "FAIL [$name]: expected exit ${expected_exit}, got ${status} (output: ${output})" >&2
    failed=$((failed + 1))
    return
  fi

  echo "PASS [$name]"
  passed=$((passed + 1))
}

# --- Non-deployable inputs (should_deploy=false -> exit 1) ---
assert_paths "empty-input" 1
assert_paths "ci-only" 1 \
  ".github/workflows/ci.yml" \
  ".github/dependabot.yml" \
  ".github/labels.json"
assert_paths "hook-only" 1 \
  ".githooks/pre-commit" \
  ".githooks/commit-msg"
assert_paths "script-only" 1 \
  "scripts/lint-shell-and-workflows.sh" \
  "scripts/check-workflow-permissions.sh" \
  "scripts/check-aspire-deploy-paths.sh" \
  "scripts/test-aspire-deploy-paths.sh"
assert_paths "api-tests-only" 1 \
  "MusicHoarder.Api.Tests/Endpoints/TrackEndpointsTests.cs" \
  "MusicHoarder.Api.Tests/MusicHoarder.Api.Tests.csproj"
assert_paths "apphost-preview-only" 1 \
  "MusicHoarder.AppHost/aspire-output-preview/docker-compose.yaml" \
  "MusicHoarder.AppHost/aspire-output-preview/nested/file.yml"
assert_paths "frontend-ignored-files" 1 \
  "frontend/README.md" \
  "frontend/CHANGELOG.md" \
  "frontend/src/lib/notes.md" \
  "frontend/src/lib/audio.test.ts" \
  "frontend/top.test.ts" \
  "frontend/src/test-setup.ts" \
  "frontend/vitest.config.ts" \
  "frontend/oxlint/generate-config.mjs" \
  "frontend/.oxlintrc.json" \
  "frontend/.oxfmtrc.json" \
  "frontend/.releaserc" \
  "frontend/components.json" \
  "frontend/.vscode/settings.json" \
  "frontend/.cursor/rules.mdc" \
  "frontend/.opencode/config.json" \
  "frontend/.mcp.json" \
  "frontend/.gitignore" \
  "frontend/scripts/ci-checks.sh" \
  "frontend/scripts/check-layout-manifest.mjs" \
  "frontend/scripts/usage/other-helper.ts"
assert_paths "sidecar-tests-and-docs" 1 \
  "sidecars/spotiflac/test_app.py" \
  "sidecars/spotiflac/README.md"
assert_paths "docs-mobile-perf-invariants" 1 \
  "README.md" \
  "CLAUDE.md" \
  "docs/SELF_HOSTING.md" \
  "mobile/capacitor.config.ts" \
  "perf/bench.ts" \
  "invariants/README.md" \
  ".claude/settings.json" \
  "pyproject.toml" \
  "requirements-python-dev.txt"

# --- Deployable inputs (should_deploy=true -> exit 0) ---
assert_paths "api-base-dockerfile" 0 "Dockerfile.api-base"
assert_paths "api-base-entrypoint" 0 "docker/api-entrypoint.sh"
assert_paths "root-dockerignore" 0 ".dockerignore"
assert_paths "api-source" 0 "MusicHoarder.Api/Program.cs"
assert_paths "service-defaults" 0 "MusicHoarder.ServiceDefaults/Extensions.cs"
assert_paths "apphost-source" 0 "MusicHoarder.AppHost/AppHost.cs"
assert_paths "directory-build-props" 0 "Directory.Build.props"
assert_paths "global-json" 0 "global.json"
assert_paths "nuget-config" 0 "nuget.config"
assert_paths "dotnet-tools-json" 0 ".config/dotnet-tools.json"
assert_paths "aspire-config-json" 0 "aspire.config.json"
assert_paths "frontend-source" 0 "frontend/src/routes/+page.svelte"
assert_paths "frontend-static-markdown" 0 "frontend/static/pricing.md"
assert_paths "frontend-dockerfile" 0 "frontend/Dockerfile"
assert_paths "frontend-dockerignore" 0 "frontend/.dockerignore"
assert_paths "frontend-offline-build-script" 0 "frontend/scripts/offline-build.ts"
assert_paths "frontend-control-names-script" 0 "frontend/scripts/usage/control-names.ts"
assert_paths "frontend-release-notes-build" 0 "frontend/release-notes/build.mjs"
assert_paths "sidecar-dockerfile" 0 "sidecars/spotiflac/Dockerfile"
assert_paths "sidecar-requirements" 0 "sidecars/spotiflac/requirements.txt"
assert_paths "sidecar-app-py" 0 "sidecars/spotiflac/app.py"
assert_paths "build-provenance-script" 0 "scripts/build-provenance.sh"
assert_paths "aspire-deploy-workflow" 0 ".github/workflows/aspire-deploy.yml"
assert_paths "setup-dotnet-cached-action" 0 ".github/actions/setup-dotnet-cached/action.yml"
assert_paths "mixed-ignored-and-deployable" 0 \
  "README.md" \
  "frontend/src/lib/audio.test.ts" \
  "sidecars/spotiflac/test_app.py" \
  "MusicHoarder.Api/Program.cs"
assert_stdin_paths "stdin-interface-deployable" 0 "frontend/src/app.html"
assert_stdin_paths "stdin-interface-ignored" 1 "frontend/scripts/ci-checks.sh"

# --- Workflow wiring assertions ---
if grep -Fq "git -c core.quotepath=false diff --no-renames --name-only -z \"\$base\" \"\$WORKFLOW_RUN_SHA\"" "$WORKFLOW"; then
  echo "PASS [workflow-uses-no-renames]"
  passed=$((passed + 1))
else
  echo "FAIL [workflow-uses-no-renames]: aspire-deploy.yml missing --no-renames diff command" >&2
  failed=$((failed + 1))
fi

if grep -Fq 'scripts/check-aspire-deploy-paths.sh' "$WORKFLOW"; then
  echo "PASS [workflow-calls-allowlist-helper]"
  passed=$((passed + 1))
else
  echo "FAIL [workflow-calls-allowlist-helper]: aspire-deploy.yml does not invoke scripts/check-aspire-deploy-paths.sh" >&2
  failed=$((failed + 1))
fi

echo
echo "passed=${passed} failed=${failed}"
if [[ "$failed" -ne 0 ]]; then
  exit 1
fi
