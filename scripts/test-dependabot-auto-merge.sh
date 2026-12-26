#!/usr/bin/env bash
# Regression tests for the hardened Dependabot auto-merge pipeline:
#   - scripts/dependabot-auto-merge-policy.sh
#   - scripts/dependabot-wait-for-ci.sh
#   - static invariants on .github/workflows/dependabot-auto-merge.yml
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
POLICY_SCRIPT="$ROOT/scripts/dependabot-auto-merge-policy.sh"
WAIT_SCRIPT="$ROOT/scripts/dependabot-wait-for-ci.sh"
RESOLVE_PR_SCRIPT="$ROOT/scripts/dependabot-resolve-pr.sh"
VERIFY_COMMITS_SCRIPT="$ROOT/scripts/dependabot-verify-commits.sh"
EXTRACT_METADATA_SCRIPT="$ROOT/scripts/dependabot-extract-metadata.sh"
WORKFLOW_FILE="$ROOT/.github/workflows/dependabot-auto-merge.yml"
SECRETS_ISSUE_WORKFLOW_FILE="$ROOT/.github/workflows/dependabot-app-secrets.yml"
RULESET_FILE="$ROOT/.github/rulesets/main.json"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

passed=0
failed=0

assert_policy() {
  local name="$1"
  local expected_eligible="$2"
  local expected_category="$3"
  local expected_reason_substr="$4"
  shift 4

  local output_file="$tmp_dir/${name}.out"
  local output status=0
  local actual_eligible actual_category actual_reason

  if output="$(env "$@" bash "$POLICY_SCRIPT" --github-output "$output_file" 2>&1)"; then
    status=0
  else
    status=$?
  fi

  if [ "$status" -ne 0 ]; then
    echo "FAIL [policy:${name}]: expected exit 0, got ${status}" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi

  actual_eligible="$(awk -F= '$1=="eligible"{print $2; exit}' "$output_file")"
  actual_category="$(awk -F= '$1=="category"{print $2; exit}' "$output_file")"
  actual_reason="$(awk -F= '$1=="reason"{sub(/^[^=]*=/, ""); print; exit}' "$output_file")"

  if [ "$actual_eligible" != "$expected_eligible" ] || [ "$actual_category" != "$expected_category" ]; then
    echo "FAIL [policy:${name}]: expected eligible=${expected_eligible} category=${expected_category}, got eligible=${actual_eligible} category=${actual_category} (reason: ${actual_reason})" >&2
    failed=$((failed + 1))
    return
  fi

  if [ -n "$expected_reason_substr" ] && [[ "$actual_reason" != *"$expected_reason_substr"* ]]; then
    echo "FAIL [policy:${name}]: reason '${actual_reason}' did not contain '${expected_reason_substr}'" >&2
    failed=$((failed + 1))
    return
  fi

  passed=$((passed + 1))
}

assert_wait_ci() {
  local name="$1"
  local expected_exit="$2"
  local expected_pattern="$3"
  local check_runs_json="$4"
  local statuses_json="${5:-}"
  local pr_json="${6:-}"

  if [ -z "$statuses_json" ]; then
    statuses_json='{"statuses":[]}'
  fi
  if [ -z "$pr_json" ]; then
    pr_json='{"state":"open","draft":false,"head":{"sha":"abc123"}}'
  fi

  local checks_file="$tmp_dir/${name}-checks.json"
  local statuses_file="$tmp_dir/${name}-statuses.json"
  local pr_file="$tmp_dir/${name}-pr.json"
  local output status=0

  printf '%s\n' "$check_runs_json" > "$checks_file"
  printf '%s\n' "$statuses_json" > "$statuses_file"
  printf '%s\n' "$pr_json" > "$pr_file"

  if output="$(bash "$WAIT_SCRIPT" \
    --sha "abc123" \
    --ruleset-file "$RULESET_FILE" \
    --check-runs-file "$checks_file" \
    --statuses-file "$statuses_file" \
    --pr-file "$pr_file" \
    --once 2>&1)"; then
    status=0
  else
    status=$?
  fi

  if [ "$status" -ne "$expected_exit" ]; then
    echo "FAIL [wait-ci:${name}]: expected exit ${expected_exit}, got ${status}" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi

  if [ -n "$expected_pattern" ] && [[ "$output" != *"$expected_pattern"* ]]; then
    echo "FAIL [wait-ci:${name}]: output did not contain '${expected_pattern}'" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi

  passed=$((passed + 1))
}

# --- Policy tests ---

assert_policy "frontend-bun-patch" "true" "eligible" "Eligible bun update in /frontend" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="5.61.0" \
  DEPENDABOT_NEW_VERSION="5.61.1" \
  DEPENDABOT_DEPENDENCY_NAMES="svelte" \
  PR_TITLE="fix(deps): bump svelte from 5.61.0 to 5.61.1" \
  PR_BODY="Bumps svelte." \
  PR_DRAFT="false"

assert_policy "frontend-bun-post1-minor" "true" "eligible" "Eligible bun update in /frontend" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="8.4.4" \
  DEPENDABOT_NEW_VERSION="8.5.0" \
  DEPENDABOT_DEPENDENCY_NAMES="vite" \
  PR_TITLE="chore(deps-dev): bump vite from 8.4.4 to 8.5.0" \
  PR_BODY="Bumps vite." \
  PR_DRAFT="false"

assert_policy "frontend-bun-grouped-safe-including-0x-patch" "true" "eligible" "Eligible bun update in /frontend" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="production-deps" \
  DEPENDABOT_DEPENDENCY_NAMES="svelte, @opentelemetry/sdk-node" \
  PR_TITLE="fix(deps): bump the production-deps group across 1 directory with 2 updates" \
  PR_BODY="| Package | From | To |
| --- | --- | --- |
| [svelte](https://github.com/sveltejs/svelte) | 5.61.0 | 5.62.0 |
| [@opentelemetry/sdk-node](https://github.com/open-telemetry/opentelemetry-js) | 0.303.0 | 0.303.1 |" \
  PR_DRAFT="false"

assert_policy "frontend-bun-major-blocked" "false" "breaking" "Major version update" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-major" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="5.61.1" \
  DEPENDABOT_NEW_VERSION="6.0.0" \
  DEPENDABOT_DEPENDENCY_NAMES="svelte" \
  PR_TITLE="fix(deps): bump svelte from 5.61.1 to 6.0.0"

assert_policy "frontend-bun-0x-minor-blocked" "false" "breaking" "Pre-1.0 (0.x) minor bump" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="0.85.0" \
  DEPENDABOT_NEW_VERSION="0.86.0" \
  DEPENDABOT_DEPENDENCY_NAMES="@opentelemetry/auto-instrumentations-node" \
  PR_TITLE="fix(deps): bump @opentelemetry/auto-instrumentations-node from 0.85.0 to 0.86.0"

assert_policy "frontend-bun-grouped-0x-minor-blocked" "false" "breaking" "Pre-1.0 (0.x) minor bump detected for @opentelemetry/sdk-node" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="production-deps" \
  PR_TITLE="fix(deps): bump the production-deps group" \
  PR_BODY="| Package | From | To |
| --- | --- | --- |
| [bits-ui](https://github.com/huntabyte/bits-ui) | 2.24.3 | 2.24.4 |
| [@opentelemetry/sdk-node](https://github.com/open-telemetry/opentelemetry-js) | 0.303.0 | 0.304.0 |"

assert_policy "frontend-bun-grouped-major-in-table-blocked" "false" "breaking" "Major version bump detected for vite" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  PR_BODY="| Package | From | To |
| --- | --- | --- |
| [vite](https://github.com/vitejs/vite) | 8.4.4 | 9.0.0 |"

assert_policy "frontend-bun-grouped-prose-safe" "true" "eligible" "Eligible bun update in /frontend" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="production-deps" \
  DEPENDABOT_DEPENDENCY_NAMES="svelte, bits-ui" \
  PR_TITLE="fix(deps): bump the production-deps group in /frontend with 2 updates" \
  PR_BODY="Updates \`svelte\` from 5.61.0 to 5.62.0
Updates \`bits-ui\` from 2.1.0 to 2.2.0" \
  PR_DRAFT="false"

assert_policy "frontend-bun-grouped-prose-0x-minor-blocked" "false" "breaking" "Pre-1.0 (0.x) minor bump detected for @opentelemetry/sdk-node" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="production-deps" \
  DEPENDABOT_DEPENDENCY_NAMES="svelte, @opentelemetry/sdk-node" \
  PR_TITLE="fix(deps): bump the production-deps group in /frontend with 2 updates" \
  PR_BODY="Updates \`svelte\` from 5.61.0 to 5.62.0
Updates \`@opentelemetry/sdk-node\` from 0.303.0 to 0.304.0" \
  PR_DRAFT="false"

assert_policy "frontend-bun-grouped-unlisted-version-blocked" "false" "breaking" "does not show which versions bits-ui" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="production-deps" \
  DEPENDABOT_DEPENDENCY_NAMES="svelte, bits-ui" \
  PR_TITLE="fix(deps): bump the production-deps group in /frontend with 2 updates" \
  PR_BODY="Updates \`svelte\` from 5.61.0 to 5.62.0" \
  PR_DRAFT="false"

assert_policy "conventional-commit-breaking-title-blocked" "false" "breaking" "Conventional Commit breaking change" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  PR_TITLE="fix(deps)!: bump bits-ui from 2.24.3 to 2.25.0"

assert_policy "breaking-change-body-blocked" "false" "breaking" "BREAKING CHANGE notice" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main" \
  PR_TITLE="fix(deps): bump bits-ui" \
  PR_BODY="Some notes

BREAKING CHANGE: removes deprecated prop."

assert_policy "breaking-change-html-heading-blocked" "false" "breaking" "breaking-change heading" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="5.0.0" \
  DEPENDABOT_NEW_VERSION="5.0.1" \
  DEPENDABOT_DEPENDENCY_NAMES="fast-check" \
  PR_TITLE="chore(deps-dev): bump fast-check from 5.0.0 to 5.0.1 in /frontend" \
  PR_BODY="<details>
<summary>Release notes</summary>
<blockquote>
<h2>Breaking changes</h2>
<ul>
<li>Only accept jumpable random generators from pure-rand</li>
</ul>
</blockquote>
</details>"

assert_policy "breaking-change-html-heading-with-attrs-blocked" "false" "breaking" "breaking-change heading" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="2.1.0" \
  DEPENDABOT_NEW_VERSION="2.2.0" \
  PR_TITLE="fix(deps): bump example from 2.1.0 to 2.2.0" \
  PR_BODY="<h3 id=\"breaking-changes\" dir=\"auto\">⚠️ Breaking Change</h3>"

assert_policy "breaking-change-markdown-heading-blocked" "false" "breaking" "breaking-change heading" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="2.1.0" \
  DEPENDABOT_NEW_VERSION="2.2.0" \
  PR_TITLE="fix(deps): bump example from 2.1.0 to 2.2.0" \
  PR_BODY="  ### ⚠️ Breaking Changes
- Removed legacy option"

assert_policy "breaking-change-markdown-hyphenated-heading-blocked" "false" "breaking" "breaking-change heading" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main" \
  PR_TITLE="fix(deps): bump example from 2.1.0 to 2.1.1" \
  PR_BODY="## Breaking-Changes
- Changed return type"

assert_policy "breaking-change-mixed-negated-and-real-heading-blocked" "false" "breaking" "breaking-change heading" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main" \
  PR_TITLE="fix(deps): bump example from 2.1.0 to 2.1.1" \
  PR_BODY="<h2>No breaking changes</h2>
<p>In package A.</p>
<h3>Breaking changes</h3>
<p>In package B.</p>"

assert_policy "non-breaking-html-no-breaking-heading-allowed" "true" "eligible" "Eligible bun update in /frontend" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="2.1.0" \
  DEPENDABOT_NEW_VERSION="2.1.1" \
  PR_TITLE="fix(deps): bump example from 2.1.0 to 2.1.1" \
  PR_BODY="<h2>No breaking changes</h2>
<p>Safe patch release.</p>"

assert_policy "non-breaking-html-without-breaking-heading-allowed" "true" "eligible" "Eligible bun update in /frontend" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main" \
  PR_TITLE="fix(deps): bump example from 2.1.0 to 2.1.1" \
  PR_BODY="<h3>Without breaking changes</h3>"

assert_policy "non-breaking-markdown-non-breaking-heading-allowed" "true" "eligible" "Eligible bun update in /frontend" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="2.1.0" \
  DEPENDABOT_NEW_VERSION="2.2.0" \
  PR_TITLE="fix(deps): bump example from 2.1.0 to 2.2.0" \
  PR_BODY="### Non-breaking changes
- Added helper"

assert_policy "breaking-change-prose-mention-allowed" "true" "eligible" "Eligible bun update in /frontend" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="2.1.0" \
  DEPENDABOT_NEW_VERSION="2.1.1" \
  PR_TITLE="fix(deps): bump example from 2.1.0 to 2.1.1" \
  PR_BODY="<h3>Release notes</h3>
<p>This release avoids breaking changes and remains backwards compatible with v2. See docs for previous breaking changes in v1.</p>"

assert_policy "empty-update-type-blocked" "false" "breaking" "Unsupported or unknown Dependabot update-type" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main"

assert_policy "draft-pr-blocked" "false" "draft" "draft" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  PR_DRAFT="true"

assert_policy "non-main-target-branch-blocked" "false" "target-branch" "only targets 'main'" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="release/v1"

# Expanded CI-gated ecosystems/directories (all 8 ci-gate-covered dependabot.yml entries).
assert_policy "perf-bun-patch" "true" "eligible" "Eligible bun update in /perf" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/perf" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main"

assert_policy "spotiflac-pip-minor" "true" "eligible" "Eligible pip update in /sidecars/spotiflac" \
  DEPENDABOT_ECOSYSTEM="pip" \
  DEPENDABOT_DIRECTORY="/sidecars/spotiflac" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="2.1.0" \
  DEPENDABOT_NEW_VERSION="2.2.0"

assert_policy "root-pip-patch" "true" "eligible" "Eligible pip update in /" \
  DEPENDABOT_ECOSYSTEM="pip" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main"

assert_policy "root-nuget-patch" "true" "eligible" "Eligible nuget update in /" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main"

assert_policy "apphost-nuget-patch" "true" "eligible" "Eligible nuget update in /MusicHoarder.AppHost" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/MusicHoarder.AppHost" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main"

assert_policy "api-tests-nuget-patch" "true" "eligible" "Eligible nuget update in /MusicHoarder.Api.Tests" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/MusicHoarder.Api.Tests" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main"

assert_policy "service-defaults-nuget-patch" "true" "eligible" "Eligible nuget update in /MusicHoarder.ServiceDefaults" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/MusicHoarder.ServiceDefaults" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main"

assert_policy "perf-seed-nuget-patch" "true" "eligible" "Eligible nuget update in /perf/seed" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/perf/seed" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main"

assert_policy "api-nuget-grouped-updated-safe" "true" "eligible" "Eligible nuget update in /MusicHoarder.Api" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/MusicHoarder.Api" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="nuget-deps" \
  DEPENDABOT_DEPENDENCY_NAMES="OpenTelemetry.Instrumentation.AspNetCore, OpenTelemetry.Instrumentation.Http, OpenTelemetry.Instrumentation.Runtime, Scalar.AspNetCore" \
  PR_TITLE="chore: Bump the nuget-deps group with 4 updates" \
  PR_BODY="Updated [OpenTelemetry.Instrumentation.AspNetCore](https://github.com/open-telemetry/opentelemetry-dotnet-contrib) from 1.21.0 to 1.22.0.

<details>
<summary>Release notes</summary>

* Updated OpenTelemetry core component version(s) to \`1.22.0\`.
</details>

Updated [OpenTelemetry.Instrumentation.Http](https://github.com/open-telemetry/opentelemetry-dotnet-contrib) from 1.21.0 to 1.22.0.
Updated [OpenTelemetry.Instrumentation.Runtime](https://github.com/open-telemetry/opentelemetry-dotnet-contrib) from 1.21.0 to 1.22.0.
Updated [Scalar.AspNetCore](https://github.com/scalar/scalar) from 3.5.2 to 3.6.0." \
  PR_DRAFT="false"

assert_policy "root-nuget-grouped-pinned-post1-safe" "true" "eligible" "Eligible nuget update in /" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="nuget-deps" \
  DEPENDABOT_DEPENDENCY_NAMES="aspire.cli, Aspire.Npgsql.EntityFrameworkCore.PostgreSQL, Microsoft.Extensions.Http.Resilience" \
  PR_TITLE="chore: Bump aspire.cli and 2 others" \
  PR_BODY="Updated [aspire.cli](https://github.com/microsoft/aspire) from 17.0.1 to 17.0.2.

Pinned [Aspire.Npgsql.EntityFrameworkCore.PostgreSQL](https://github.com/microsoft/aspire) at 17.0.2.

Pinned \`Microsoft.Extensions.Http.Resilience\` at 11.1.0." \
  PR_DRAFT="false"

assert_policy "api-nuget-grouped-updated-0x-minor-blocked" "false" "breaking" "Pre-1.0 (0.x) minor bump detected for Some.PreRelease.Pkg" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/MusicHoarder.Api" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="nuget-deps" \
  DEPENDABOT_DEPENDENCY_NAMES="Scalar.AspNetCore, Some.PreRelease.Pkg" \
  PR_TITLE="chore: Bump the nuget-deps group with 2 updates" \
  PR_BODY="Updated [Scalar.AspNetCore](https://github.com/scalar/scalar) from 3.5.2 to 3.6.0.
Updated [Some.PreRelease.Pkg](https://github.com/example/pkg) from 0.4.0 to 0.5.0." \
  PR_DRAFT="false"

assert_policy "root-nuget-grouped-updated-major-blocked" "false" "breaking" "Major version bump detected for Scalar.AspNetCore" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="nuget-deps" \
  DEPENDABOT_DEPENDENCY_NAMES="Scalar.AspNetCore" \
  PR_TITLE="chore: Bump the nuget-deps group with 1 update" \
  PR_BODY="Updated [Scalar.AspNetCore](https://github.com/scalar/scalar) from 3.5.2 to 4.0.0." \
  PR_DRAFT="false"

assert_policy "root-nuget-grouped-pinned-0x-blocked" "false" "breaking" "Pre-1.0 (0.x) pinned package detected for Some.PreRelease.Pin" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="nuget-deps" \
  DEPENDABOT_DEPENDENCY_NAMES="aspire.cli, Some.PreRelease.Pin" \
  PR_TITLE="chore: Bump aspire.cli and 1 other" \
  PR_BODY="Updated [aspire.cli](https://github.com/microsoft/aspire) from 17.0.1 to 17.0.2.
Pinned [Some.PreRelease.Pin](https://github.com/example/pin) at 0.9.1." \
  PR_DRAFT="false"

assert_policy "root-nuget-grouped-pinned-non-semver-blocked" "false" "breaking" "does not show which versions Some.NonSemver.Pin" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="nuget-deps" \
  DEPENDABOT_DEPENDENCY_NAMES="aspire.cli, Some.NonSemver.Pin" \
  PR_TITLE="chore: Bump aspire.cli and 1 other" \
  PR_BODY="Updated [aspire.cli](https://github.com/microsoft/aspire) from 17.0.1 to 17.0.2.
Pinned [Some.NonSemver.Pin](https://github.com/example/pin) at latest." \
  PR_DRAFT="false"

# 4-segment versions, PEP 440 suffixes, bare-name transitive pins, and fail-closed unparseable semver.
assert_policy "root-nuget-single-4seg-0x-minor-blocked" "false" "breaking" "Pre-1.0 (0.x) minor bump detected for Some.FourPart.Pkg" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="0.1.0.0" \
  DEPENDABOT_NEW_VERSION="0.2.0.0" \
  DEPENDABOT_DEPENDENCY_NAMES="Some.FourPart.Pkg" \
  PR_TITLE="chore(deps): bump Some.FourPart.Pkg from 0.1.0.0 to 0.2.0.0" \
  PR_DRAFT="false"

assert_policy "root-nuget-single-5seg-unparseable-blocked" "false" "breaking" "Unable to parse semver versions for Some.FivePart.Pkg" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="1.2.3.4.5" \
  DEPENDABOT_NEW_VERSION="1.2.3.4.6" \
  DEPENDABOT_DEPENDENCY_NAMES="Some.FivePart.Pkg" \
  PR_DRAFT="false"

assert_policy "spotiflac-pip-single-malformed-unparseable-blocked" "false" "breaking" "Unable to parse semver versions for some-pkg" \
  DEPENDABOT_ECOSYSTEM="pip" \
  DEPENDABOT_DIRECTORY="/sidecars/spotiflac" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="1.2.foo" \
  DEPENDABOT_NEW_VERSION="1.2.bar" \
  DEPENDABOT_DEPENDENCY_NAMES="some-pkg" \
  PR_DRAFT="false"

assert_policy "spotiflac-pip-single-previous-only-unparseable-blocked" "false" "breaking" "Unable to parse semver version for some-pkg" \
  DEPENDABOT_ECOSYSTEM="pip" \
  DEPENDABOT_DIRECTORY="/sidecars/spotiflac" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="1.2.foo" \
  DEPENDABOT_DEPENDENCY_NAMES="some-pkg" \
  PR_DRAFT="false"

assert_policy "root-nuget-grouped-4seg-safe" "true" "eligible" "Eligible nuget update in /" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="nuget-deps" \
  DEPENDABOT_DEPENDENCY_NAMES="Some.FourPart.Pkg" \
  PR_TITLE="chore: Bump the nuget-deps group with 1 update" \
  PR_BODY="Updated [Some.FourPart.Pkg](https://github.com/example/pkg) from 1.2.3.4 to 1.2.3.5." \
  PR_DRAFT="false"

assert_policy "spotiflac-pip-grouped-pep440-safe" "true" "eligible" "Eligible pip update in /sidecars/spotiflac" \
  DEPENDABOT_ECOSYSTEM="pip" \
  DEPENDABOT_DIRECTORY="/sidecars/spotiflac" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="python-deps" \
  DEPENDABOT_DEPENDENCY_NAMES="httpx, pydantic, uvicorn, starlette" \
  PR_TITLE="chore(deps): bump the python-deps group in /sidecars/spotiflac with 4 updates" \
  PR_BODY="| Package | From | To |
| --- | --- | --- |
| [httpx](https://github.com/encode/httpx) | 0.168.0 | 0.168.0.post1 |
| [pydantic](https://github.com/pydantic/pydantic) | 2.11.0 | 2.11.0.dev0 |
| [uvicorn](https://github.com/encode/uvicorn) | 1.2.0a1 | 1.2.0b1 |
| [starlette](https://github.com/encode/starlette) | 1.3.0rc1 | 1.3.0rc2 |" \
  PR_DRAFT="false"

assert_policy "root-nuget-grouped-bare-pinned-safe" "true" "eligible" "Eligible nuget update in /" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="nuget-deps" \
  DEPENDABOT_DEPENDENCY_NAMES="aspire.cli, YamlDotNet" \
  PR_TITLE="chore: Bump aspire.cli and 1 other" \
  PR_BODY="Updated [aspire.cli](https://github.com/microsoft/aspire) from 17.0.1 to 17.0.2.

Pinned YamlDotNet at 18.1.2." \
  PR_DRAFT="false"

assert_policy "root-nuget-grouped-bare-pinned-0x-blocked" "false" "breaking" "Pre-1.0 (0.x) pinned package detected for Some.PreRelease.Pin" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="nuget-deps" \
  DEPENDABOT_DEPENDENCY_NAMES="aspire.cli, Some.PreRelease.Pin" \
  PR_TITLE="chore: Bump aspire.cli and 1 other" \
  PR_BODY="Updated [aspire.cli](https://github.com/microsoft/aspire) from 17.0.1 to 17.0.2.
Pinned Some.PreRelease.Pin at 0.9.1." \
  PR_DRAFT="false"

assert_policy "root-nuget-grouped-bare-pinned-non-semver-blocked" "false" "breaking" "does not show which versions Some.NonSemver.Pin" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="nuget-deps" \
  DEPENDABOT_DEPENDENCY_NAMES="aspire.cli, Some.NonSemver.Pin" \
  PR_TITLE="chore: Bump aspire.cli and 1 other" \
  PR_BODY="Updated [aspire.cli](https://github.com/microsoft/aspire) from 17.0.1 to 17.0.2.
Pinned Some.NonSemver.Pin at latest." \
  PR_DRAFT="false"

assert_policy "root-nuget-grouped-malformed-version-blocked" "false" "breaking" "does not show which versions Some.Bad.Pkg" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="nuget-deps" \
  DEPENDABOT_DEPENDENCY_NAMES="Some.Bad.Pkg" \
  PR_TITLE="chore: Bump the nuget-deps group with 1 update" \
  PR_BODY="Updated [Some.Bad.Pkg](https://github.com/example/pkg) from 1.2.3.4.5 to 1.2.3.4.6." \
  PR_DRAFT="false"

assert_policy "root-docker-patch" "true" "eligible" "Eligible docker update in /" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main"

assert_policy "frontend-docker-minor" "true" "eligible" "Eligible docker update in /frontend" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main"

assert_policy "spotiflac-docker-patch" "true" "eligible" "Eligible docker update in /sidecars/spotiflac" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/sidecars/spotiflac" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch" \
  DEPENDABOT_TARGET_BRANCH="main"

# Docker digest-only updates (empty update-type when base images are pinned by @sha256: digest).
assert_policy "frontend-docker-digest-7char" "true" "eligible" "Eligible docker update in /frontend (digest-update)" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="da81667" \
  DEPENDABOT_NEW_VERSION="7e14789" \
  DEPENDABOT_DEPENDENCY_NAMES="oven/bun" \
  PR_TITLE="chore(deps): bump oven/bun from da81667 to 7e14789 in /frontend" \
  PR_BODY="Bumps oven/bun from \`da81667\` to \`7e14789\`." \
  PR_DRAFT="false"

assert_policy "root-docker-digest-sha256-64char" "true" "eligible" "Eligible docker update in / (digest-update)" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" \
  DEPENDABOT_NEW_VERSION="sha256:fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210" \
  DEPENDABOT_DEPENDENCY_NAMES="mcr.microsoft.com/dotnet/aspnet" \
  PR_TITLE="chore(deps): bump mcr.microsoft.com/dotnet/aspnet in /" \
  PR_DRAFT="false"

assert_policy "frontend-docker-grouped-digest-table" "true" "eligible" "Eligible docker update in /frontend (digest-update)" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="docker-frontend-images" \
  DEPENDABOT_DEPENDENCY_NAMES="oven/bun, nginx" \
  PR_TITLE="chore(deps): bump the docker-frontend-images group in /frontend with 2 updates" \
  PR_BODY="| Package | From | To |
| --- | --- | --- |
| [oven/bun](https://hub.docker.com/r/oven/bun) | \`da81667\` | \`7e14789\` |
| \`nginx\` | \`sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\` | \`sha256:fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210\` |" \
  PR_DRAFT="false"

assert_policy "spotiflac-docker-grouped-digest-prose" "true" "eligible" "Eligible docker update in /sidecars/spotiflac (digest-update)" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/sidecars/spotiflac" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="docker-spotiflac-images" \
  DEPENDABOT_DEPENDENCY_NAMES="python, uv" \
  PR_TITLE="chore(deps): bump the docker-spotiflac-images group in /sidecars/spotiflac with 2 updates" \
  PR_BODY="Updates \`python\` from \`a1b2c3d\` to \`d4e5f60\`.
Bumps \`uv\` from 1111111 to 2222222." \
  PR_DRAFT="false"

# Real dependabot/fetch-metadata@v3.1.0 output for digest-pinned Docker PRs (PR #1535):
# empty update-type, empty previous-version, base tag in new-version, bare-name body prose.
assert_policy "frontend-docker-digest-pr1535-body-fallback" "true" "eligible" "Eligible docker update in /frontend (digest-update)" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="" \
  DEPENDABOT_NEW_VERSION="1-alpine" \
  DEPENDABOT_DEPENDENCY_NAMES="oven/bun" \
  PR_TITLE="chore(deps): bump oven/bun from da81667 to 7e14789 in /frontend" \
  PR_BODY="Bumps oven/bun from \`da81667\` to \`7e14789\`.

Dependabot will resolve any conflicts with this PR as long as you don't alter it yourself." \
  PR_DRAFT="false"

assert_policy "root-docker-digest-equal-tag-metadata-body-fallback" "true" "eligible" "Eligible docker update in / (digest-update)" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="10.0-alpine" \
  DEPENDABOT_NEW_VERSION="10.0-alpine" \
  DEPENDABOT_DEPENDENCY_NAMES="mcr.microsoft.com/dotnet/aspnet" \
  PR_TITLE="chore(deps): bump mcr.microsoft.com/dotnet/aspnet in /" \
  PR_BODY="Bumps mcr.microsoft.com/dotnet/aspnet from \`sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\` to \`sha256:fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210\`." \
  PR_DRAFT="false"

assert_policy "frontend-docker-grouped-digest-bare-prose" "true" "eligible" "Eligible docker update in /frontend (digest-update)" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="docker-frontend-images" \
  DEPENDABOT_DEPENDENCY_NAMES="oven/bun, mcr.microsoft.com/dotnet/aspnet" \
  PR_TITLE="chore(deps): bump the docker-frontend-images group in /frontend with 2 updates" \
  PR_BODY="Bumps oven/bun from \`da81667\` to \`7e14789\`.
Bumps mcr.microsoft.com/dotnet/aspnet from \`0123456\` to \`fedcba9\`." \
  PR_DRAFT="false"

assert_policy "docker-empty-update-type-non-digest-tags-blocked" "false" "breaking" "Unsupported or unknown Dependabot update-type" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="alpine" \
  DEPENDABOT_NEW_VERSION="bookworm" \
  DEPENDABOT_DEPENDENCY_NAMES="oven/bun"

assert_policy "docker-empty-update-type-date-tag-blocked" "false" "breaking" "Unsupported or unknown Dependabot update-type" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="20260101" \
  DEPENDABOT_NEW_VERSION="20260102" \
  DEPENDABOT_DEPENDENCY_NAMES="debian"

assert_policy "docker-empty-update-type-equal-digests-blocked" "false" "breaking" "Unsupported or unknown Dependabot update-type" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="da81667" \
  DEPENDABOT_NEW_VERSION="DA81667" \
  DEPENDABOT_DEPENDENCY_NAMES="oven/bun"

assert_policy "docker-empty-update-type-missing-versions-blocked" "false" "breaking" "Unsupported or unknown Dependabot update-type" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_NAMES="oven/bun"

assert_policy "docker-grouped-empty-names-blocked" "false" "breaking" "names no packages" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="docker-frontend-images" \
  DEPENDABOT_DEPENDENCY_NAMES="" \
  PR_BODY="Updates \`oven/bun\` from \`da81667\` to \`7e14789\`."

assert_policy "docker-grouped-missing-image-in-body-blocked" "false" "breaking" "does not show which versions nginx" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="docker-frontend-images" \
  DEPENDABOT_DEPENDENCY_NAMES="oven/bun, nginx" \
  PR_BODY="Updates \`oven/bun\` from \`da81667\` to \`7e14789\`."

assert_policy "docker-grouped-non-digest-tag-blocked" "false" "breaking" "does not show which versions nginx" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="docker-frontend-images" \
  DEPENDABOT_DEPENDENCY_NAMES="oven/bun, nginx" \
  PR_BODY="| Package | From | To |
| --- | --- | --- |
| oven/bun | \`da81667\` | \`7e14789\` |
| nginx | alpine | bookworm |"

assert_policy "docker-empty-update-type-conflicting-tags-with-body-digests-blocked" "false" "breaking" "Unsupported or unknown Dependabot update-type" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="1-alpine" \
  DEPENDABOT_NEW_VERSION="2-alpine" \
  DEPENDABOT_DEPENDENCY_NAMES="oven/bun" \
  PR_BODY="Bumps oven/bun from \`da81667\` to \`7e14789\`."

assert_policy "docker-empty-update-type-base-tag-empty-body-blocked" "false" "breaking" "PR body does not show differing hex digests for oven/bun" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="" \
  DEPENDABOT_NEW_VERSION="1-alpine" \
  DEPENDABOT_DEPENDENCY_NAMES="oven/bun" \
  PR_BODY=""

assert_policy "docker-empty-update-type-base-tag-equal-body-digests-blocked" "false" "breaking" "PR body does not show differing hex digests for oven/bun" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="" \
  DEPENDABOT_NEW_VERSION="1-alpine" \
  DEPENDABOT_DEPENDENCY_NAMES="oven/bun" \
  PR_BODY="Bumps oven/bun from \`da81667\` to \`DA81667\`."

assert_policy "docker-empty-update-type-base-tag-wrong-pkg-in-body-blocked" "false" "breaking" "PR body does not show differing hex digests for oven/bun" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="" \
  DEPENDABOT_NEW_VERSION="1-alpine" \
  DEPENDABOT_DEPENDENCY_NAMES="oven/bun" \
  PR_BODY="Bumps nginx from \`da81667\` to \`7e14789\`."

assert_policy "docker-empty-update-type-base-tag-empty-names-blocked" "false" "breaking" "no dependency names provided" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="" \
  DEPENDABOT_NEW_VERSION="1-alpine" \
  DEPENDABOT_DEPENDENCY_NAMES="" \
  PR_BODY="Bumps oven/bun from \`da81667\` to \`7e14789\`."

assert_policy "docker-grouped-digest-with-semver-entry-blocked" "false" "breaking" "does not show which versions nginx moves between (expected differing hex digests)" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_DEPENDENCY_GROUP="docker-frontend-images" \
  DEPENDABOT_DEPENDENCY_NAMES="oven/bun, nginx" \
  PR_BODY="Bumps oven/bun from \`da81667\` to \`7e14789\`.
Bumps nginx from 1.25.0 to 1.25.1."

assert_policy "docker-major-tag-bump-blocked" "false" "breaking" "Major version update" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-major" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="1.2.0" \
  DEPENDABOT_NEW_VERSION="2.0.0" \
  DEPENDABOT_DEPENDENCY_NAMES="oven/bun"

assert_policy "docker-0x-minor-tag-bump-blocked" "false" "breaking" "Pre-1.0 (0.x) minor bump" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/sidecars/spotiflac" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-minor" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="0.5.0" \
  DEPENDABOT_NEW_VERSION="0.6.0" \
  DEPENDABOT_DEPENDENCY_NAMES="uv"

assert_policy "docker-unknown-update-type-blocked" "false" "breaking" "Unsupported or unknown Dependabot update-type" \
  DEPENDABOT_ECOSYSTEM="docker" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="version-update:unknown" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="da81667" \
  DEPENDABOT_NEW_VERSION="7e14789"

assert_policy "non-docker-empty-update-type-with-digests-blocked" "false" "breaking" "Unsupported or unknown Dependabot update-type" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/frontend" \
  DEPENDABOT_UPDATE_TYPE="" \
  DEPENDABOT_TARGET_BRANCH="main" \
  DEPENDABOT_PREVIOUS_VERSION="da81667" \
  DEPENDABOT_NEW_VERSION="7e14789" \
  DEPENDABOT_DEPENDENCY_NAMES="svelte"

# Excluded ecosystems/directories remain out of scope.
assert_policy "github-actions-out-of-scope" "false" "out-of-scope" "scoped to CI-gated ecosystems/directories" \
  DEPENDABOT_ECOSYSTEM="github-actions" \
  DEPENDABOT_DIRECTORY="/" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch"

assert_policy "invariants-pip-out-of-scope" "false" "out-of-scope" "scoped to CI-gated ecosystems/directories" \
  DEPENDABOT_ECOSYSTEM="pip" \
  DEPENDABOT_DIRECTORY="/invariants" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch"

assert_policy "mobile-bun-out-of-scope" "false" "out-of-scope" "scoped to CI-gated ecosystems/directories" \
  DEPENDABOT_ECOSYSTEM="bun" \
  DEPENDABOT_DIRECTORY="/mobile" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch"

assert_policy "mobile-android-gradle-out-of-scope" "false" "out-of-scope" "scoped to CI-gated ecosystems/directories" \
  DEPENDABOT_ECOSYSTEM="gradle" \
  DEPENDABOT_DIRECTORY="/mobile/android" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch"

assert_policy "mobile-plugin-android-gradle-out-of-scope" "false" "out-of-scope" "scoped to CI-gated ecosystems/directories" \
  DEPENDABOT_ECOSYSTEM="gradle" \
  DEPENDABOT_DIRECTORY="/mobile/plugin/android" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch"

assert_policy "dotnet-tools-out-of-scope" "false" "out-of-scope" "scoped to CI-gated ecosystems/directories" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/.config" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch"

assert_policy "untracked-nuget-subdir-out-of-scope" "false" "out-of-scope" "scoped to CI-gated ecosystems/directories" \
  DEPENDABOT_ECOSYSTEM="nuget" \
  DEPENDABOT_DIRECTORY="/untracked-tool" \
  DEPENDABOT_UPDATE_TYPE="version-update:semver-patch"

# --- CI wait / verification tests ---

ALL_GREEN_CHECKS='{
  "check_runs": [
    {"id": 1, "name": "compose-drift", "status": "completed", "conclusion": "success"},
    {"id": 2, "name": "workflow-permissions", "status": "completed", "conclusion": "success"},
    {"id": 3, "name": "shell-and-workflow-lint", "status": "completed", "conclusion": "success"},
    {"id": 4, "name": "dotnet", "status": "completed", "conclusion": "success"},
    {"id": 5, "name": "frontend", "status": "completed", "conclusion": "success"},
    {"id": 6, "name": "spotiflac", "status": "completed", "conclusion": "success"},
    {"id": 7, "name": "perf", "status": "completed", "conclusion": "success"},
    {"id": 8, "name": "docker-builds-gate", "status": "completed", "conclusion": "success"},
    {"id": 9, "name": "semantic-release-dry-run-gate", "status": "completed", "conclusion": "success"},
    {"id": 10, "name": "ci-gate", "status": "completed", "conclusion": "success"},
    {"id": 11, "name": "conventional-commit", "status": "completed", "conclusion": "success"},
    {"id": 12, "name": "auto-merge", "status": "in_progress", "conclusion": null}
  ]
}'

assert_wait_ci "all-required-green" 0 "All 2 required CI checks passed" "$ALL_GREEN_CHECKS"

# Live ruleset drift case: dotnet + frontend passed, but docker-builds-gate & ci-gate are still running.
assert_wait_ci "ruleset-drift-pending-ci-gate" 2 "Waiting for required CI checks" '{
  "check_runs": [
    {"id": 4, "name": "dotnet", "status": "completed", "conclusion": "success"},
    {"id": 5, "name": "frontend", "status": "completed", "conclusion": "success"},
    {"id": 8, "name": "docker-builds-gate", "status": "in_progress", "conclusion": null},
    {"id": 9, "name": "ci-gate", "status": "queued", "conclusion": null},
    {"id": 10, "name": "conventional-commit", "status": "completed", "conclusion": "success"}
  ]
}'

# Required check skipped unexpectedly must fail fast.
assert_wait_ci "required-check-skipped-fails" 1 "Required CI checks did not succeed: ci-gate (skipped)" \
  "$(jq '.check_runs |= map(if .name == "ci-gate" then .conclusion = "skipped" else . end)' <<< "$ALL_GREEN_CHECKS")"

# Required check failed must fail fast.
assert_wait_ci "required-check-failed" 1 "Required CI checks did not succeed: ci-gate (failure)" \
  "$(jq '.check_runs |= map(if .name == "ci-gate" then .conclusion = "failure" else . end)' <<< "$ALL_GREEN_CHECKS")"

# Non-advisory extra check (e.g. CodeQL) failed must fail fast even if ci-gate passed.
assert_wait_ci "non-advisory-codeql-failed" 1 "Non-advisory CI checks failed: Analyze (javascript-typescript) (failure)" \
  "$(jq '.check_runs += [{"id": 20, "name": "Analyze (javascript-typescript)", "status": "completed", "conclusion": "failure"}]' <<< "$ALL_GREEN_CHECKS")"

# Advisory check (invariants / z3-invariants) failed must NOT block merge.
assert_wait_ci "advisory-invariants-failed-allowed" 0 "All 2 required CI checks passed" \
  "$(jq '.check_runs += [{"id": 21, "name": "invariants", "status": "completed", "conclusion": "failure"}, {"id": 22, "name": "z3-invariants", "status": "completed", "conclusion": "failure"}]' <<< "$ALL_GREEN_CHECKS")"

# Cancelled non-required check (e.g. CodeQL Detect changed languages) must NOT block merge.
assert_wait_ci "non-required-check-cancelled-allowed" 0 "All 2 required CI checks passed" \
  "$(jq '.check_runs += [{"id": 23, "name": "Detect changed languages", "status": "completed", "conclusion": "cancelled"}]' <<< "$ALL_GREEN_CHECKS")"

# Cancelled required check must still fail fast.
assert_wait_ci "required-check-cancelled-fails" 1 "Required CI checks did not succeed: ci-gate (cancelled)" \
  "$(jq '.check_runs |= map(if .name == "ci-gate" then .conclusion = "cancelled" else . end)' <<< "$ALL_GREEN_CHECKS")"

# Re-run: older failed ci-gate (id 9) superseded by newer passing ci-gate (id 99).
assert_wait_ci "rerun-latest-wins" 0 "All 2 required CI checks passed" \
  "$(jq '.check_runs |= map(if .name == "ci-gate" then .conclusion = "failure" else . end) | .check_runs += [{"id": 99, "name": "ci-gate", "status": "completed", "conclusion": "success"}]' <<< "$ALL_GREEN_CHECKS")"

# A real response is about 5 KB per check run, too large for one command line argument on the CI
# runners (128 KiB). Newer kernels allow more, so this one is over 6 MB to fail everywhere.
assert_wait_ci "large-api-response" 0 "All 2 required CI checks passed" \
  "$(jq '.check_runs |= map(.output = {text: ("x" * 600000)})' <<< "$ALL_GREEN_CHECKS")"

# Commit status failure must fail fast.
assert_wait_ci "commit-status-failure" 1 "Commit statuses failed: preview/deploy (failure)" \
  "$ALL_GREEN_CHECKS" \
  '{"statuses":[{"context":"preview/deploy","state":"failure"}]}'

# Stale head SHA on PR must fail fast.
assert_wait_ci "stale-head-sha-aborts" 1 "head SHA changed from abc123 to def456" \
  "$ALL_GREEN_CHECKS" \
  '{"statuses":[]}' \
  '{"state":"open","draft":false,"head":{"sha":"def456"}}'

# --- PR resolution and validation tests ---

assert_resolve_pr() {
  local name="$1"
  local expected_exit="$2"
  local expected_pattern="$3"
  local pr_number="$4"
  local pr_json="$5"
  local extra_flag="${6:-}"

  local pr_file="$tmp_dir/resolve-${name}.json"
  local out_file="$tmp_dir/resolve-${name}.out"
  local output status=0
  local args=(
    --repo "Jeffreyyvdb/MusicHoarder"
    --pr-number "$pr_number"
    --pr-file "$pr_file"
    --github-output "$out_file"
  )

  printf '%s\n' "$pr_json" > "$pr_file"
  : > "$out_file"

  if [ -n "$extra_flag" ]; then
    args+=("$extra_flag")
  fi

  if output="$(bash "$RESOLVE_PR_SCRIPT" "${args[@]}" 2>&1)"; then
    status=0
  else
    status=$?
  fi

  if [ "$status" -ne "$expected_exit" ]; then
    echo "FAIL [resolve-pr:${name}]: expected exit ${expected_exit}, got ${status}" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi

  if [ -n "$expected_pattern" ] && [[ "$output" != *"$expected_pattern"* ]]; then
    echo "FAIL [resolve-pr:${name}]: output did not contain '${expected_pattern}'" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi

  passed=$((passed + 1))
}

VALID_PR_JSON='{
  "number": 1673,
  "state": "open",
  "draft": false,
  "title": "chore(deps): bump fastapi from 0.168.3 to 0.168.4 in /sidecars/spotiflac",
  "body": "Bumps fastapi from 0.168.3 to 0.168.4.\n\nSecond line of body.",
  "html_url": "https://github.com/Jeffreyyvdb/MusicHoarder/pull/1673",
  "user": {"login": "dependabot[bot]"},
  "base": {"ref": "main"},
  "head": {
    "ref": "dependabot/pip/sidecars/spotiflac/fastapi-0.168.4",
    "sha": "1111111111111111111111111111111111111111",
    "repo": {"full_name": "Jeffreyyvdb/MusicHoarder"}
  }
}'

assert_resolve_pr "valid-open-dependabot-pr" 0 "Verified PR #1673 metadata" "1673" "$VALID_PR_JSON" "--reject-draft"
assert_resolve_pr "non-dependabot-author-fails" 1 "not 'dependabot[bot]'" "1673" \
  "$(jq '.user.login = "octocat"' <<< "$VALID_PR_JSON")" "--reject-draft"
assert_resolve_pr "fork-pr-fails" 1 "refusing fork or external pull request" "1673" \
  "$(jq '.head.repo.full_name = "attacker/MusicHoarder"' <<< "$VALID_PR_JSON")" "--reject-draft"
assert_resolve_pr "deleted-fork-null-repo-fails" 1 "refusing fork or external pull request" "1673" \
  "$(jq '.head.repo = null' <<< "$VALID_PR_JSON")" "--reject-draft"
assert_resolve_pr "non-main-base-fails" 1 "not 'main'" "1673" \
  "$(jq '.base.ref = "release/v2"' <<< "$VALID_PR_JSON")" "--reject-draft"
assert_resolve_pr "closed-pr-fails" 1 "is not open" "1673" \
  "$(jq '.state = "closed"' <<< "$VALID_PR_JSON")" "--reject-draft"
assert_resolve_pr "draft-pr-rejected-on-dispatch" 1 "is a draft; refusing workflow_dispatch" "1673" \
  "$(jq '.draft = true' <<< "$VALID_PR_JSON")" "--reject-draft"
assert_resolve_pr "draft-pr-allowed-without-reject-flag" 0 "draft=true" "1673" \
  "$(jq '.draft = true' <<< "$VALID_PR_JSON")"
assert_resolve_pr "invalid-pr-number-fails" 1 "Invalid pull request number" "1673/../evil" "$VALID_PR_JSON" "--reject-draft"

# --- Branch-wide commit verification tests ---

assert_verify_commits() {
  local name="$1"
  local expected_exit="$2"
  local expected_pattern="$3"
  local commits_json="$4"
  local expected_head_sha="${5:-}"

  local commits_file="$tmp_dir/commits-${name}.json"
  local msg_file="$tmp_dir/commits-${name}.msg"
  local output status=0
  local args=(
    --commits-file "$commits_file"
    --output-first-commit-message "$msg_file"
  )

  printf '%s\n' "$commits_json" > "$commits_file"
  if [ -n "$expected_head_sha" ]; then
    args+=(--expected-head-sha "$expected_head_sha")
  fi

  if output="$(bash "$VERIFY_COMMITS_SCRIPT" "${args[@]}" 2>&1)"; then
    status=0
  else
    status=$?
  fi

  if [ "$status" -ne "$expected_exit" ]; then
    echo "FAIL [verify-commits:${name}]: expected exit ${expected_exit}, got ${status}" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi

  if [ -n "$expected_pattern" ] && [[ "$output" != *"$expected_pattern"* ]]; then
    echo "FAIL [verify-commits:${name}]: output did not contain '${expected_pattern}'" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi

  passed=$((passed + 1))
}

VERIFIED_COMMIT_1='{
  "sha": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
  "author": {"login": "dependabot[bot]"},
  "committer": {"login": "web-flow"},
  "commit": {
    "message": "fix(deps): bump svelte from 5.61.0 to 5.61.1 in /frontend\n\n---\nupdated-dependencies:\n- dependency-name: svelte\n  update-type: version-update:semver-patch\n...",
    "verification": {"verified": true, "reason": "valid"}
  }
}'
VERIFIED_COMMIT_2='{
  "sha": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
  "author": {"login": "dependabot[bot]"},
  "committer": {"login": "web-flow"},
  "commit": {
    "message": "fix(deps): rebase svelte",
    "verification": {"verified": true, "reason": "valid"}
  }
}'
HUMAN_SECOND_COMMIT='{
  "sha": "cccccccccccccccccccccccccccccccccccccccc",
  "author": {"login": "Jeffreyyvdb"},
  "committer": {"login": "web-flow"},
  "commit": {
    "message": "chore: manual tweak",
    "verification": {"verified": true, "reason": "valid"}
  }
}'
UNSIGNED_SECOND_COMMIT='{
  "sha": "dddddddddddddddddddddddddddddddddddddddd",
  "author": {"login": "dependabot[bot]"},
  "committer": {"login": "web-flow"},
  "commit": {
    "message": "fix(deps): unsigned commit",
    "verification": {"verified": false, "reason": "unsigned"}
  }
}'
NULL_AUTHOR_COMMIT='{
  "sha": "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee",
  "author": null,
  "committer": {"login": "web-flow"},
  "commit": {
    "message": "fix(deps): unlinked author",
    "verification": {"verified": true, "reason": "valid"}
  }
}'
FORGED_AUTHOR_COMMIT='{
  "sha": "9999999999999999999999999999999999999999",
  "author": {"login": "dependabot[bot]"},
  "committer": {"login": "someone-with-push-access"},
  "commit": {
    "message": "fix(deps): dependabot named as author, signed with a personal key",
    "verification": {"verified": true, "reason": "valid"}
  }
}'

assert_verify_commits "single-verified-commit" 0 "Verified all 1 commit(s)" \
  "[${VERIFIED_COMMIT_1}]" "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
assert_verify_commits "multiple-verified-commits" 0 "Verified all 2 commit(s)" \
  "[${VERIFIED_COMMIT_1}, ${VERIFIED_COMMIT_2}]" "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
assert_verify_commits "paginated-slurped-verified-commits" 0 "Verified all 2 commit(s)" \
  "[[${VERIFIED_COMMIT_1}], [${VERIFIED_COMMIT_2}]]" "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
assert_verify_commits "second-commit-by-human-fails" 1 "author=Jeffreyyvdb" \
  "[${VERIFIED_COMMIT_1}, ${HUMAN_SECOND_COMMIT}]" "cccccccccccccccccccccccccccccccccccccccc"
assert_verify_commits "second-commit-unsigned-fails" 1 "verified=false" \
  "[${VERIFIED_COMMIT_1}, ${UNSIGNED_SECOND_COMMIT}]" "dddddddddddddddddddddddddddddddddddddddd"
assert_verify_commits "null-author-commit-fails" 1 "author=<null>" \
  "[${VERIFIED_COMMIT_1}, ${NULL_AUTHOR_COMMIT}]" "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee"
assert_verify_commits "forged-author-signed-by-a-person-fails" 1 "committer=someone-with-push-access" \
  "[${VERIFIED_COMMIT_1}, ${FORGED_AUTHOR_COMMIT}]" "9999999999999999999999999999999999999999"
assert_verify_commits "empty-commits-fails" 1 "0 commits" "[]"
assert_verify_commits "head-sha-mismatch-fails" 1 "does not match expected head SHA" \
  "[${VERIFIED_COMMIT_1}]" "ffffffffffffffffffffffffffffffffffffffff"

if grep -Fq "dependency-name: svelte" "$tmp_dir/commits-single-verified-commit.msg"; then
  passed=$((passed + 1))
else
  echo "FAIL [verify-commits:first-commit-msg]: expected first commit message to be written" >&2
  failed=$((failed + 1))
fi

# --- workflow_dispatch metadata extractor tests ---

assert_extract_metadata() {
  local name="$1"
  local expected_exit="$2"
  local head_ref="$3"
  local base_ref="$4"
  local commit_msg="$5"
  local expected_kv_or_err="$6"

  local msg_file="$tmp_dir/meta-${name}.msg"
  local out_file="$tmp_dir/meta-${name}.out"
  local output status=0

  printf '%s\n' "$commit_msg" > "$msg_file"
  : > "$out_file"

  if output="$(bash "$EXTRACT_METADATA_SCRIPT" \
    --commit-message-file "$msg_file" \
    --head-ref "$head_ref" \
    --base-ref "$base_ref" \
    --github-output "$out_file" 2>&1)"; then
    status=0
  else
    status=$?
  fi

  if [ "$status" -ne "$expected_exit" ]; then
    echo "FAIL [extract-meta:${name}]: expected exit ${expected_exit}, got ${status}" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi

  if [ "$expected_exit" -ne 0 ]; then
    if [ -n "$expected_kv_or_err" ] && [[ "$output" != *"$expected_kv_or_err"* ]]; then
      echo "FAIL [extract-meta:${name}]: error output did not contain '${expected_kv_or_err}'" >&2
      echo "$output" >&2
      failed=$((failed + 1))
      return
    fi
    passed=$((passed + 1))
    return
  fi

  local line
  while IFS= read -r line; do
    [ -n "$line" ] || continue
    if ! grep -Fxq -- "$line" "$out_file"; then
      echo "FAIL [extract-meta:${name}]: missing expected output '${line}'" >&2
      echo "Actual output:" >&2
      cat "$out_file" >&2
      failed=$((failed + 1))
      return
    fi
  done <<< "$expected_kv_or_err"

  passed=$((passed + 1))
}

SINGLE_PATCH_MSG='fix(deps): bump svelte from 5.61.0 to 5.61.1 in /frontend

Bumps [svelte](https://github.com/sveltejs/svelte) from 5.61.0 to 5.61.1.
- [Release notes](https://github.com/sveltejs/svelte/releases)

---
updated-dependencies:
- dependency-name: svelte
  dependency-version: 5.61.1
  dependency-type: direct:production
  update-type: version-update:semver-patch
...

Signed-off-by: dependabot[bot] <support@github.com>'

assert_extract_metadata "single-package-patch" 0 \
  "dependabot/bun/frontend/svelte-5.61.1" "main" "$SINGLE_PATCH_MSG" \
  "package-ecosystem=bun
directory=/frontend
update-type=version-update:semver-patch
target-branch=main
previous-version=5.61.0
new-version=5.61.1
dependency-names=svelte
dependency-group="

ROOT_PIP_MSG='chore(deps): bump ruff from 0.11.0 to 0.11.1

Bumps [ruff](https://github.com/astral-sh/ruff) from 0.11.0 to 0.11.1.

---
updated-dependencies:
- dependency-name: ruff
  dependency-version: 0.11.1
  dependency-type: direct:development
  update-type: version-update:semver-patch
...

Signed-off-by: dependabot[bot] <support@github.com>'

assert_extract_metadata "root-directory-pip" 0 \
  "dependabot/pip/ruff-0.11.1" "main" "$ROOT_PIP_MSG" \
  "package-ecosystem=pip
directory=/
update-type=version-update:semver-patch
target-branch=main
previous-version=0.11.0
new-version=0.11.1
dependency-names=ruff
dependency-group="

NESTED_PIP_MSG='chore(deps): bump fastapi from 0.168.3 to 0.168.4 in /sidecars/spotiflac

Bumps [fastapi](https://github.com/fastapi/fastapi) from 0.168.3 to 0.168.4.

---
updated-dependencies:
- dependency-name: fastapi
  dependency-version: 0.168.4
  dependency-type: direct:production
  update-type: version-update:semver-patch
...

Signed-off-by: dependabot[bot] <support@github.com>'

assert_extract_metadata "nested-directory-pip" 0 \
  "dependabot/pip/sidecars/spotiflac/fastapi-0.168.4" "main" "$NESTED_PIP_MSG" \
  "package-ecosystem=pip
directory=/sidecars/spotiflac
update-type=version-update:semver-patch
target-branch=main
previous-version=0.168.3
new-version=0.168.4
dependency-names=fastapi
dependency-group="

GROUPED_MIXED_MSG='fix(deps): bump the production-deps group in /frontend with 2 updates

Bumps the production-deps group in /frontend with 2 updates.

---
Some release note prose with a horizontal rule above it.

---
updated-dependencies:
- dependency-name: "@opentelemetry/sdk-node"
  dependency-version: 0.303.1
  dependency-type: direct:production
  update-type: version-update:semver-patch
  dependency-group: production-deps
- dependency-name: svelte
  dependency-version: 5.62.0
  dependency-type: direct:production
  update-type: version-update:semver-minor
  dependency-group: production-deps
...

Signed-off-by: dependabot[bot] <support@github.com>'

assert_extract_metadata "grouped-mixed-patch-and-minor" 0 \
  "dependabot/bun/frontend/production-deps-1234567890" "main" "$GROUPED_MIXED_MSG" \
  "package-ecosystem=bun
directory=/frontend
update-type=version-update:semver-minor
target-branch=main
previous-version=
new-version=
dependency-names=@opentelemetry/sdk-node, svelte
dependency-group=production-deps"

# shellcheck disable=SC2016 # backticks are literal Markdown characters in the commit message fixture
DOCKER_DIGEST_MSG='chore(deps): bump oven/bun from `da81667` to `7e14789` in /frontend

Bumps oven/bun from `da81667` to `7e14789`.

---
updated-dependencies:
- dependency-name: oven/bun
  dependency-version: 1-alpine
  dependency-type: direct:production
...

Signed-off-by: dependabot[bot] <support@github.com>'

assert_extract_metadata "docker-digest-single" 0 \
  "dependabot/docker/frontend/oven-bun-7e14789" "main" "$DOCKER_DIGEST_MSG" \
  "package-ecosystem=docker
directory=/frontend
update-type=
target-branch=main
previous-version=da81667
new-version=7e14789
dependency-names=oven/bun
dependency-group="

DOCKER_GROUPED_DIGEST_MSG='chore(deps): bump the docker-frontend-images group in /frontend with 2 updates

Bumps the docker-frontend-images group in /frontend with 2 updates.

---
updated-dependencies:
- dependency-name: oven/bun
  dependency-version: 1-alpine
  dependency-type: direct:production
  dependency-group: docker-frontend-images
- dependency-name: nginx
  dependency-version: 1.27-alpine
  dependency-type: direct:production
  dependency-group: docker-frontend-images
...

Signed-off-by: dependabot[bot] <support@github.com>'

assert_extract_metadata "docker-digest-grouped" 0 \
  "dependabot/docker/frontend/docker-frontend-images-abc123" "main" "$DOCKER_GROUPED_DIGEST_MSG" \
  "package-ecosystem=docker
directory=/frontend
update-type=
target-branch=main
previous-version=
new-version=
dependency-names=oven/bun, nginx
dependency-group=docker-frontend-images"

GITHUB_ACTIONS_MSG='chore(deps): bump actions/checkout from 4 to 5

---
updated-dependencies:
- dependency-name: actions/checkout
  dependency-version: 5.0.0
  dependency-type: direct:production
  update-type: version-update:semver-major
...'

assert_extract_metadata "github-actions-ecosystem-normalized" 0 \
  "dependabot/github_actions/actions-checkout-5" "main" "$GITHUB_ACTIONS_MSG" \
  "package-ecosystem=github-actions
directory=/
update-type=version-update:semver-major
target-branch=main
dependency-names=actions/checkout"

# End-to-end check: extracted Docker digest metadata feeds directly into dependabot-auto-merge-policy.sh.
docker_meta_out="$tmp_dir/meta-docker-digest-single.out"
assert_policy "e2e-dispatch-docker-digest" "true" "eligible" "Eligible docker update in /frontend (digest-update)" \
  DEPENDABOT_ECOSYSTEM="$(awk -F= '$1=="package-ecosystem"{print $2; exit}' "$docker_meta_out")" \
  DEPENDABOT_DIRECTORY="$(awk -F= '$1=="directory"{print $2; exit}' "$docker_meta_out")" \
  DEPENDABOT_UPDATE_TYPE="$(awk -F= '$1=="update-type"{print $2; exit}' "$docker_meta_out")" \
  DEPENDABOT_TARGET_BRANCH="$(awk -F= '$1=="target-branch"{print $2; exit}' "$docker_meta_out")" \
  DEPENDABOT_PREVIOUS_VERSION="$(awk -F= '$1=="previous-version"{print $2; exit}' "$docker_meta_out")" \
  DEPENDABOT_NEW_VERSION="$(awk -F= '$1=="new-version"{print $2; exit}' "$docker_meta_out")" \
  DEPENDABOT_DEPENDENCY_NAMES="$(awk -F= '$1=="dependency-names"{print $2; exit}' "$docker_meta_out")" \
  DEPENDABOT_DEPENDENCY_GROUP="$(awk -F= '$1=="dependency-group"{print $2; exit}' "$docker_meta_out")" \
  PR_TITLE="chore(deps): bump oven/bun from da81667 to 7e14789 in /frontend" \
  PR_BODY="Bumps oven/bun from \`da81667\` to \`7e14789\`." \
  PR_DRAFT="false"

# Malformed commit messages and invalid branch refs must fail closed.
assert_extract_metadata "malformed-missing-yaml" 1 \
  "dependabot/bun/frontend/svelte-5.61.1" "main" \
  "fix(deps): bump svelte from 5.61.0 to 5.61.1" \
  "lacks a terminated YAML"

assert_extract_metadata "malformed-unterminated-yaml" 1 \
  "dependabot/bun/frontend/svelte-5.61.1" "main" \
  $'fix(deps): bump svelte\n\n---\nupdated-dependencies:\n- dependency-name: svelte\n  update-type: version-update:semver-patch' \
  "lacks a terminated YAML"

assert_extract_metadata "malformed-empty-dependencies" 1 \
  "dependabot/bun/frontend/svelte-5.61.1" "main" \
  $'fix(deps): bump svelte\n\n---\nupdated-dependencies:\n...' \
  "contains no 'updated-dependencies' entries"

assert_extract_metadata "malformed-missing-dependency-name" 1 \
  "dependabot/bun/frontend/svelte-5.61.1" "main" \
  $'fix(deps): bump svelte\n\n---\nupdated-dependencies:\n- dependency-version: 5.61.1\n  update-type: version-update:semver-patch\n...' \
  "missing 'dependency-name'"

assert_extract_metadata "malformed-missing-update-type-non-docker" 1 \
  "dependabot/bun/frontend/svelte-5.61.1" "main" \
  $'fix(deps): bump svelte from 5.61.0 to 5.61.1\n\n---\nupdated-dependencies:\n- dependency-name: svelte\n  dependency-version: 5.61.1\n...' \
  "Missing required 'update-type'"

assert_extract_metadata "malformed-unknown-update-type" 1 \
  "dependabot/bun/frontend/svelte-5.61.1" "main" \
  $'fix(deps): bump svelte\n\n---\nupdated-dependencies:\n- dependency-name: svelte\n  update-type: version-update:mystery\n...' \
  "Unrecognized update-type"

assert_extract_metadata "malformed-conflicting-groups" 1 \
  "dependabot/bun/frontend/production-deps-123" "main" \
  $'fix(deps): bump\n\n---\nupdated-dependencies:\n- dependency-name: svelte\n  update-type: version-update:semver-patch\n  dependency-group: group-a\n- dependency-name: vite\n  update-type: version-update:semver-patch\n  dependency-group: group-b\n...' \
  "Conflicting dependency-group"

assert_extract_metadata "malformed-unclosed-quote" 1 \
  "dependabot/bun/frontend/svelte-5.61.1" "main" \
  $'fix(deps): bump\n\n---\nupdated-dependencies:\n- dependency-name: "svelte\n  update-type: version-update:semver-patch\n...' \
  "Malformed quoted YAML scalar"

assert_extract_metadata "malformed-docker-digest-missing-from-to" 1 \
  "dependabot/docker/frontend/oven-bun-7e14789" "main" \
  $'chore(deps): bump oven/bun in /frontend\n\n---\nupdated-dependencies:\n- dependency-name: oven/bun\n  dependency-version: 1-alpine\n...' \
  "missing 'from <prev> to <new>'"

assert_extract_metadata "malformed-non-dependabot-ref" 1 \
  "feature/my-branch" "main" "$SINGLE_PATCH_MSG" \
  "does not start with 'dependabot/'"

assert_extract_metadata "malformed-path-traversal-ref" 1 \
  "dependabot/bun/../frontend/svelte-5.61.1" "main" "$SINGLE_PATCH_MSG" \
  "invalid directory segment"

assert_extract_metadata "malformed-multi-directory-update" 1 \
  "dependabot/bun/multi-1234567890" "main" \
  $'fix(deps): bump group across 2 directories\n\n---\nupdated-dependencies:\n- dependency-name: svelte\n  update-type: version-update:semver-patch\n  dependency-group: all\n...' \
  "Multi-directory Dependabot update"

# --- Static workflow invariants on dependabot-auto-merge.yml ---

check_workflow_invariant() {
  local name="$1"
  local mode="$2"
  local pattern="$3"
  local target_file="${4:-$WORKFLOW_FILE}"

  if [ "$mode" = "must-contain" ]; then
    if grep -Eq "$pattern" "$target_file"; then
      passed=$((passed + 1))
    else
      echo "FAIL [workflow:${name}]: ${target_file} missing expected pattern '${pattern}'" >&2
      failed=$((failed + 1))
    fi
  elif [ "$mode" = "must-not-contain" ]; then
    if grep -Eq "$pattern" "$target_file"; then
      echo "FAIL [workflow:${name}]: ${target_file} must not match '${pattern}'" >&2
      failed=$((failed + 1))
    else
      passed=$((passed + 1))
    fi
  fi
}

# Regression guard for insight 598b76bc-ba09-41b0-a4cc-3810e664115f: never fall back to GITHUB_TOKEN for merge.
check_workflow_invariant "no-github-token-merge-fallback" "must-not-contain" 'steps\.app-token\.outputs\.token[[:space:]]*\|\|[[:space:]]*secrets\.GITHUB_TOKEN'
check_workflow_invariant "no-job-contents-write" "must-not-contain" '^[[:space:]]+contents:[[:space:]]*write'
check_workflow_invariant "uses-policy-script" "must-contain" 'scripts/dependabot-auto-merge-policy\.sh'
check_workflow_invariant "uses-ruleset-preflight" "must-contain" 'steps\.ruleset-preflight\.outputs\.ci_gate_required == '\''true'\'''
check_workflow_invariant "uses-wait-for-ci-script" "must-contain" 'scripts/dependabot-wait-for-ci\.sh'
check_workflow_invariant "uses-match-head-commit" "must-contain" 'gh pr merge .*--match-head-commit'
check_workflow_invariant "checkout-trusted-ref" "must-contain" "ref:[[:space:]]*\\\$\\{\\{[[:space:]]*github\\.event_name == 'workflow_dispatch' && 'main' \\|\\| github\\.event\\.pull_request\\.base\\.sha[[:space:]]*\\}\\}"
check_workflow_invariant "no-pr-head-checkout" "must-not-contain" '^[[:space:]]+ref:[[:space:]]*.*(head\.sha|head_sha|head\.ref|head_ref|refs/pull/)'
check_workflow_invariant "has-workflow-dispatch" "must-contain" '^[[:space:]]+workflow_dispatch:'
check_workflow_invariant "concurrency-pr-or-dispatch-input" "must-contain" 'group:[[:space:]]*dependabot-auto-merge-\$\{\{[[:space:]]*github\.event\.pull_request\.number[[:space:]]*\|\|[[:space:]]*inputs\.pr_number[[:space:]]*\}\}'
check_workflow_invariant "uses-resolve-pr-script" "must-contain" 'scripts/dependabot-resolve-pr\.sh'
check_workflow_invariant "uses-verify-commits-script" "must-contain" 'scripts/dependabot-verify-commits\.sh'
check_workflow_invariant "uses-extract-metadata-script" "must-contain" 'scripts/dependabot-extract-metadata\.sh'
check_workflow_invariant "uploads-readiness-artifact" "must-contain" 'name:[[:space:]]*dependabot-app-secrets-status'

# Companion workflow_run invariants for Dependabot App secrets tracking issue.
check_workflow_invariant "secrets-wf-workflow-run" "must-contain" 'workflows:[[:space:]]*\["Dependabot auto-merge"\]' "$SECRETS_ISSUE_WORKFLOW_FILE"
check_workflow_invariant "secrets-wf-job-issues-write" "must-contain" '^[[:space:]]+issues:[[:space:]]*write' "$SECRETS_ISSUE_WORKFLOW_FILE"
check_workflow_invariant "secrets-wf-no-contents-write" "must-not-contain" '^[[:space:]]+contents:[[:space:]]*write' "$SECRETS_ISSUE_WORKFLOW_FILE"
check_workflow_invariant "secrets-wf-no-pr-checkout" "must-not-contain" '^[[:space:]]+ref:[[:space:]]*.*(head_sha|head_branch|pull_request)' "$SECRETS_ISSUE_WORKFLOW_FILE"
check_workflow_invariant "secrets-wf-uses-sync-script" "must-contain" 'scripts/sync-dependabot-app-secrets-issue\.sh' "$SECRETS_ISSUE_WORKFLOW_FILE"

# --- Behavioral tests for the `Check GitHub App credentials` step ---

app_creds_script="$tmp_dir/app-creds-step.sh"
awk '
  /^[[:space:]]*- name: Check GitHub App credentials$/ { in_step = 1; next }
  in_step && /^[[:space:]]*run: \|$/ { in_run = 1; next }
  in_run {
    if ($0 ~ /^[[:space:]]*$/) { print ""; next }
    if ($0 ~ /^          /) { sub(/^          /, ""); print; next }
    exit
  }
' "$WORKFLOW_FILE" > "$app_creds_script"

if [ ! -s "$app_creds_script" ]; then
  echo "FAIL [app-creds:extract]: failed to extract Check GitHub App credentials step script" >&2
  failed=$((failed + 1))
else
  passed=$((passed + 1))
fi

assert_app_creds_step() {
  local name="$1"
  local policy_eligible="$2"
  local policy_category="$3"
  local pr_number="$4"
  local app_id="$5"
  local private_key="$6"
  local expected_configured="$7"
  local expected_has_id="$8"
  local expected_has_key="$9"
  local expected_warning="${10}"
  local expected_summary="${11}"

  local case_dir="$tmp_dir/app-creds-${name}"
  local gh_out="$case_dir/github_output"
  local gh_sum="$case_dir/github_summary"
  local stdout_out=""
  local status_json=""
  mkdir -p "$case_dir"
  : > "$gh_out"
  : > "$gh_sum"

  if ! stdout_out="$(
    AUTO_MERGE_APP_ID="$app_id" \
    AUTO_MERGE_APP_PRIVATE_KEY="$private_key" \
    POLICY_ELIGIBLE="$policy_eligible" \
    POLICY_CATEGORY="$policy_category" \
    PR_NUMBER="$pr_number" \
    GITHUB_OUTPUT="$gh_out" \
    GITHUB_STEP_SUMMARY="$gh_sum" \
    RUNNER_TEMP="$case_dir" \
    bash "$app_creds_script" 2>&1
  )"; then
    echo "FAIL [app-creds:${name}]: step exited non-zero" >&2
    echo "$stdout_out" >&2
    failed=$((failed + 1))
    return
  fi

  status_json="$case_dir/dependabot-app-secrets-status.json"
  if [ ! -s "$status_json" ]; then
    echo "FAIL [app-creds:${name}]: missing status JSON artifact" >&2
    failed=$((failed + 1))
    return
  fi

  if ! jq -e \
    --argjson configured "$expected_configured" \
    --argjson has_app_id "$expected_has_id" \
    --argjson has_private_key "$expected_has_key" \
    --arg category "$policy_category" \
    --argjson pr_number "$pr_number" \
    '
      .configured == $configured
      and .has_app_id == $has_app_id
      and .has_private_key == $has_private_key
      and .category == $category
      and .pr_number == $pr_number
    ' "$status_json" >/dev/null; then
    echo "FAIL [app-creds:${name}]: unexpected status JSON: $(cat "$status_json")" >&2
    failed=$((failed + 1))
    return
  fi

  if [ -n "$expected_warning" ]; then
    if [[ "$stdout_out" != *"::warning::"* || "$stdout_out" != *"$expected_warning"* ]]; then
      echo "FAIL [app-creds:${name}]: expected ::warning:: containing '${expected_warning}', got '${stdout_out}'" >&2
      failed=$((failed + 1))
      return
    fi
  elif [[ "$stdout_out" == *"::warning::"* ]]; then
    echo "FAIL [app-creds:${name}]: unexpected ::warning:: in '${stdout_out}'" >&2
    failed=$((failed + 1))
    return
  fi

  local summary_text=""
  summary_text="$(<"$gh_sum")"
  if [ -n "$expected_summary" ]; then
    if [[ "$summary_text" != *"$expected_summary"* ]]; then
      echo "FAIL [app-creds:${name}]: expected summary containing '${expected_summary}', got '${summary_text}'" >&2
      failed=$((failed + 1))
      return
    fi
  elif [ -n "$summary_text" ]; then
    echo "FAIL [app-creds:${name}]: expected empty summary when configured, got '${summary_text}'" >&2
    failed=$((failed + 1))
    return
  fi

  # Verify secret values are never leaked into stdout, GITHUB_OUTPUT, summary, or status JSON.
  local combined=""
  combined="${stdout_out}$(<"$gh_out")${summary_text}$(<"$status_json")"
  if [ -n "$app_id" ] && [[ "$combined" == *"$app_id"* ]]; then
    echo "FAIL [app-creds:${name}]: AUTO_MERGE_APP_ID value leaked!" >&2
    failed=$((failed + 1))
    return
  fi
  if [ -n "$private_key" ] && [[ "$combined" == *"$private_key"* ]]; then
    echo "FAIL [app-creds:${name}]: AUTO_MERGE_APP_PRIVATE_KEY value leaked!" >&2
    failed=$((failed + 1))
    return
  fi

  passed=$((passed + 1))
}

assert_app_creds_step "eligible-missing-both" "true" "eligible" "1513" "" "" "false" "false" "false" \
  "skipping auto-merge" "### Auto-merge skipped (missing GitHub App secrets)"

assert_app_creds_step "breaking-missing-both" "false" "breaking" "1536" "" "" "false" "false" "false" \
  "skipping the breaking-change manual-review notice comment" "### Breaking-change notice skipped (missing GitHub App secrets)"

assert_app_creds_step "eligible-partial-no-leak" "true" "eligible" "1540" "Iv1.SECRET_APP_ID_TEST" "" "false" "true" "false" \
  "skipping auto-merge" "### Auto-merge skipped (missing GitHub App secrets)"

assert_app_creds_step "eligible-configured-no-leak" "true" "eligible" "1541" "Iv1.SECRET_APP_ID_TEST" "SECRET_PRIVATE_KEY_MATERIAL" "true" "true" "true" \
  "" ""

if [ "$failed" -ne 0 ]; then
  echo "dependabot auto-merge regression tests: ${passed} passed, ${failed} failed" >&2
  exit 1
fi

echo "dependabot auto-merge regression tests passed (${passed}/${passed}) ✓"
