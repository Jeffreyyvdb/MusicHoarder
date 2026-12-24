#!/usr/bin/env bash
# Regression tests for scripts/looping-validate-triage.sh.
#
# Verifies that validate_patch_path enforces a default-deny allowlist of application source and
# test trees while rejecting build, lint, script, compose, package, and container files (both
# outside and inside allowed trees), path traversal, and absolute paths.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
VALIDATOR="$ROOT/scripts/looping-validate-triage.sh"
REPORT_ID="lp_abcdefgh23"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

repo_dir="$tmp_dir/repo"
mkdir -p "$repo_dir"

git -C "$repo_dir" init -q
git -C "$repo_dir" config user.name "Test"
git -C "$repo_dir" config user.email "test@example.com"

seed_file() {
  local rel="$1"
  local content="$2"
  mkdir -p "$repo_dir/$(dirname "$rel")"
  printf '%s\n' "$content" > "$repo_dir/$rel"
}

seed_file "Directory.Build.props" "<Project />"
seed_file "frontend/oxlint/svelte-markup.mjs" "export default {};"
seed_file "frontend/.oxlintrc.json" "{}"
seed_file "mobile/scripts/prepare-www.mjs" "console.log('prep');"
seed_file "docker-compose.yml" "services: {}"
seed_file ".github/workflows/ci.yml" "name: CI"
seed_file "MusicHoarder.Api/MusicHoarder.Api.csproj" "<Project />"
seed_file "MusicHoarder.Api/Program.cs" "// api"
seed_file "MusicHoarder.Api.Tests/ExampleTests.cs" "// test"
seed_file "MusicHoarder.ServiceDefaults/Extensions.cs" "// defaults"
seed_file "frontend/src/lib/example.ts" "export const x = 1;"
seed_file "frontend/static/robots.txt" "User-agent: *"
seed_file "mobile/www/app.js" "console.log('ok');"
seed_file "mobile/test/app.test.js" "console.log('test');"
seed_file "sidecars/spotiflac/app.py" "def main(): pass"
seed_file "sidecars/spotiflac/Dockerfile" "FROM scratch"
seed_file "sidecars/spotiflac/requirements.txt" "flask==3.0.0"

git -C "$repo_dir" add .
git -C "$repo_dir" commit -q -m "chore: seed fixture repo"

write_triage_json() {
  local out_dir="$1"
  cat > "$out_dir/triage-result.json" <<EOF
{
  "reportId": "${REPORT_ID}",
  "status": "done",
  "summary": "Synthetic triage test.",
  "issue": {
    "title": "Test issue",
    "body": "Synthetic issue body.\n\n<sub>Looping report \`${REPORT_ID}\`</sub>",
    "labels": ["looping", "bug"]
  },
  "pr": {
    "create": true,
    "slug": "test-fix",
    "title": "fix(test): synthetic fix",
    "body": "Synthetic PR body."
  }
}
EOF
}

passed=0
failed=0

run_patch_case() {
  local name="$1"
  local expected_exit="$2"
  local expected_pattern="$3"
  local patch_content="$4"
  local case_dir="$tmp_dir/case-${name}"
  local output=""
  local status=0

  mkdir -p "$case_dir"
  write_triage_json "$case_dir"
  printf '%s\n' "$patch_content" > "$case_dir/fix.patch"

  if output="$(cd "$repo_dir" && bash "$VALIDATOR" --check-apply "$case_dir" "$REPORT_ID" 2>&1)"; then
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

  if [[ -n "$expected_pattern" && "$output" != *"$expected_pattern"* ]]; then
    echo "FAIL [$name]: output did not contain '${expected_pattern}'" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi

  passed=$((passed + 1))
}

make_modify_patch() {
  local rel="$1"
  local old_line="$2"
  local new_line="$3"
  cat <<EOF
diff --git a/${rel} b/${rel}
--- a/${rel}
+++ b/${rel}
@@ -1 +1 @@
-${old_line}
+${new_line}
EOF
}

make_new_file_patch() {
  local rel="$1"
  local line="$2"
  cat <<EOF
diff --git a/${rel} b/${rel}
new file mode 100644
--- /dev/null
+++ b/${rel}
@@ -0,0 +1 @@
+${line}
EOF
}

# --- Cases that MUST fail (outside allowed trees) ---

run_patch_case "reject-directory-build-props" 1 "outside allowed application source/test trees" \
  "$(make_modify_patch "Directory.Build.props" "<Project />" "<Project><PropertyGroup /></Project>")"

run_patch_case "reject-frontend-oxlint-script" 1 "outside allowed application source/test trees" \
  "$(make_modify_patch "frontend/oxlint/svelte-markup.mjs" "export default {};" "export default { bad: true };")"

run_patch_case "reject-frontend-oxlintrc" 1 "outside allowed application source/test trees" \
  "$(make_modify_patch "frontend/.oxlintrc.json" "{}" '{"rules":{}}')"

run_patch_case "reject-mobile-scripts" 1 "outside allowed application source/test trees" \
  "$(make_modify_patch "mobile/scripts/prepare-www.mjs" "console.log('prep');" "console.log('pwn');")"

run_patch_case "reject-docker-compose" 1 "outside allowed application source/test trees" \
  "$(make_modify_patch "docker-compose.yml" "services: {}" "services: { evil: {} }")"

run_patch_case "reject-root-suffix-dockerfile" 1 "outside allowed application source/test trees" \
  "$(make_new_file_patch "custom.Dockerfile" "FROM scratch")"

run_patch_case "reject-github-workflow" 1 "outside allowed application source/test trees" \
  "$(make_modify_patch ".github/workflows/ci.yml" "name: CI" "name: Compromised")"

run_patch_case "reject-unknown-root-config" 1 "outside allowed application source/test trees" \
  "$(make_new_file_patch "new-tool.config.mjs" "export default {};")"

# --- Cases that MUST fail (build, package, or container files inside allowed trees) ---

run_patch_case "reject-api-csproj" 1 "not allowed to modify build, package, or container file" \
  "$(make_modify_patch "MusicHoarder.Api/MusicHoarder.Api.csproj" "<Project />" "<Project><PropertyGroup /></Project>")"

run_patch_case "reject-nested-props" 1 "not allowed to modify build, package, or container file" \
  "$(make_new_file_patch "MusicHoarder.Api/Directory.Build.props" "<Project />")"

run_patch_case "reject-nested-targets" 1 "not allowed to modify build, package, or container file" \
  "$(make_new_file_patch "MusicHoarder.Api/Custom.targets" "<Project />")"

run_patch_case "reject-sidecar-dockerfile" 1 "not allowed to modify build, package, or container file" \
  "$(make_modify_patch "sidecars/spotiflac/Dockerfile" "FROM scratch" "FROM alpine:3.20")"

run_patch_case "reject-sidecar-dockerfile-prefix" 1 "not allowed to modify build, package, or container file" \
  "$(make_new_file_patch "sidecars/spotiflac/Dockerfile.dev" "FROM scratch")"

run_patch_case "reject-sidecar-dockerfile-suffix" 1 "not allowed to modify build, package, or container file" \
  "$(make_new_file_patch "sidecars/spotiflac/custom.Dockerfile" "FROM scratch")"

run_patch_case "reject-sidecar-dot-dockerignore" 1 "not allowed to modify build, package, or container file" \
  "$(make_new_file_patch "sidecars/spotiflac/.dockerignore" "*")"

run_patch_case "reject-nested-suffix-dockerignore" 1 "not allowed to modify build, package, or container file" \
  "$(make_new_file_patch "frontend/src/app.dockerignore" "*")"

run_patch_case "reject-nested-package-json" 1 "not allowed to modify build, package, or container file" \
  "$(make_new_file_patch "frontend/src/package.json" "{}")"

run_patch_case "reject-nested-bun-lock" 1 "not allowed to modify build, package, or container file" \
  "$(make_new_file_patch "frontend/src/bun.lock" "{}")"

run_patch_case "reject-sidecar-requirements" 1 "not allowed to modify build, package, or container file" \
  "$(make_modify_patch "sidecars/spotiflac/requirements.txt" "flask==3.0.0" "flask==3.1.0")"

run_patch_case "reject-sidecar-requirements-dev" 1 "not allowed to modify build, package, or container file" \
  "$(make_new_file_patch "sidecars/spotiflac/requirements-dev.txt" "pytest==8.0.0")"

run_patch_case "reject-sidecar-pyproject" 1 "not allowed to modify build, package, or container file" \
  "$(make_new_file_patch "sidecars/spotiflac/pyproject.toml" "[project]")"

# --- Cases that MUST fail (unsafe paths & mixed patches) ---

run_patch_case "reject-path-traversal" 1 "unsafe path" \
  "$(make_modify_patch "frontend/src/../../Directory.Build.props" "<Project />" "<Project />")"

run_patch_case "reject-absolute-path" 1 "unsafe path" \
  "diff --git /etc/passwd /etc/passwd
--- /etc/passwd
+++ /etc/passwd
@@ -1 +1 @@
-a
+b"

run_patch_case "reject-mixed-allowed-and-disallowed" 1 "outside allowed application source/test trees" \
  "$(make_modify_patch "frontend/src/lib/example.ts" "export const x = 1;" "export const x = 2;")
$(make_modify_patch "Directory.Build.props" "<Project />" "<Project><PropertyGroup /></Project>")"

# --- Cases that MUST fail (symlinks, submodules, and binary payloads inside allowed trees) ---

run_patch_case "reject-new-symlink-mode" 1 "disallowed file mode '120000'" \
  "diff --git a/frontend/src/poc-symlink-escape b/frontend/src/poc-symlink-escape
new file mode 120000
--- /dev/null
+++ b/frontend/src/poc-symlink-escape
@@ -0,0 +1 @@
+../../.github/workflows/ci.yml"

run_patch_case "reject-mode-change-to-symlink" 1 "disallowed file mode '120000'" \
  "diff --git a/frontend/src/lib/example.ts b/frontend/src/lib/example.ts
old mode 100644
new mode 120000
--- a/frontend/src/lib/example.ts
+++ b/frontend/src/lib/example.ts
@@ -1 +1 @@
-export const x = 1;
+../../../.github/workflows/ci.yml"

run_patch_case "reject-new-submodule-mode" 1 "disallowed file mode '160000'" \
  "diff --git a/frontend/src/submod b/frontend/src/submod
new file mode 160000
--- /dev/null
+++ b/frontend/src/submod
@@ -0,0 +1 @@
+Subproject commit 0123456789abcdef0123456789abcdef01234567"

run_patch_case "reject-deleted-symlink-mode" 1 "disallowed file mode '120000'" \
  "diff --git a/frontend/src/lib/example.ts b/frontend/src/lib/example.ts
deleted file mode 120000
--- a/frontend/src/lib/example.ts
+++ /dev/null
@@ -1 +0,0 @@
-export const x = 1;"

run_patch_case "reject-index-symlink-mode" 1 "disallowed file mode '120000'" \
  "diff --git a/frontend/src/lib/example.ts b/frontend/src/lib/example.ts
index 1111111..2222222 120000
--- a/frontend/src/lib/example.ts
+++ b/frontend/src/lib/example.ts
@@ -1 +1 @@
-export const x = 1;
+../../../.github/workflows/ci.yml"

run_patch_case "reject-git-binary-patch" 1 "binary diff payload" \
  'diff --git a/frontend/static/icon.bin b/frontend/static/icon.bin
new file mode 100644
index 0000000..1111111
GIT binary patch
literal 4
LcmZQzU|<0R002M$

literal 0
HcmV?d00001'

run_patch_case "reject-binary-files-differ" 1 "binary diff payload" \
  'diff --git a/frontend/static/icon.bin b/frontend/static/icon.bin
new file mode 100644
index 0000000..1111111
Binary files /dev/null and b/frontend/static/icon.bin differ'

run_patch_case "reject-index-without-object-ids" 1 "malformed index header" \
  "diff --git a/frontend/src/lib/example.ts b/frontend/src/lib/example.ts
index .. 120000
--- a/frontend/src/lib/example.ts
+++ b/frontend/src/lib/example.ts
@@ -1 +1 @@
-export const x = 1;
+../../../.github/workflows/ci.yml"

run_patch_case "reject-legacy-rename-from-disallowed-path" 1 "outside allowed applicat" \
  "diff --git a/frontend/src/escape b/frontend/src/escape
similarity index 100%
rename old AGENTS.md
rename new frontend/src/escape"

run_patch_case "reject-files-differ" 1 "binary diff payload" \
  "diff --git a/frontend/static/icon.bin b/frontend/static/icon.bin
new file mode 100644
Files /dev/null and b/frontend/static/icon.bin differ"

# A shell variable cannot hold a NUL, so this case writes its patch straight to the file.
nul_dir="$tmp_dir/case-reject-nul-bytes"
mkdir -p "$nul_dir"
write_triage_json "$nul_dir"
printf 'diff --git a/frontend/src/bin b/frontend/src/bin\nnew file mode 100755\n--- /dev/null\n+++ b/frontend/src/bin\n@@ -0,0 +1 @@\n+ELF\0\n' > "$nul_dir/fix.patch"
if nul_output="$(cd "$repo_dir" && bash "$VALIDATOR" --check-apply "$nul_dir" "$REPORT_ID" 2>&1)" \
  || [[ "$nul_output" != *"contains NUL bytes"* ]]; then
  echo "FAIL [reject-nul-bytes]: expected a NUL byte rejection" >&2
  echo "$nul_output" >&2
  failed=$((failed + 1))
else
  passed=$((passed + 1))
fi

# --- Cases that MUST pass (allowed application source & test trees) ---

run_patch_case "allow-new-executable-file-100755" 0 "looping triage artifact validation passed" \
  'diff --git a/sidecars/spotiflac/run.py b/sidecars/spotiflac/run.py
new file mode 100755
--- /dev/null
+++ b/sidecars/spotiflac/run.py
@@ -0,0 +1 @@
+#!/usr/bin/env python3'

run_patch_case "allow-hunk-text-mentioning-disallowed-headers" 0 "looping triage artifact validation passed" \
  "diff --git a/frontend/static/robots.txt b/frontend/static/robots.txt
--- a/frontend/static/robots.txt
+++ b/frontend/static/robots.txt
@@ -1 +1,8 @@
-User-agent: *
+User-agent: *
+new file mode 120000
+new file mode 160000
+old mode 100644
+new mode 120000
+index 1111111..2222222 120000
+GIT binary patch
+Binary files /dev/null and b/frontend/static/icon.bin differ"

run_patch_case "allow-frontend-src" 0 "looping triage artifact validation passed" \
  "$(make_modify_patch "frontend/src/lib/example.ts" "export const x = 1;" "export const x = 2;")"

run_patch_case "allow-frontend-static" 0 "looping triage artifact validation passed" \
  "$(make_modify_patch "frontend/static/robots.txt" "User-agent: *" "User-agent: MusicHoarder")"

run_patch_case "allow-api-cs" 0 "looping triage artifact validation passed" \
  "$(make_modify_patch "MusicHoarder.Api/Program.cs" "// api" "// api fixed")"

run_patch_case "allow-api-tests-cs" 0 "looping triage artifact validation passed" \
  "$(make_modify_patch "MusicHoarder.Api.Tests/ExampleTests.cs" "// test" "// test fixed")"

run_patch_case "allow-service-defaults-cs" 0 "looping triage artifact validation passed" \
  "$(make_modify_patch "MusicHoarder.ServiceDefaults/Extensions.cs" "// defaults" "// defaults fixed")"

run_patch_case "allow-mobile-www" 0 "looping triage artifact validation passed" \
  "$(make_modify_patch "mobile/www/app.js" "console.log('ok');" "console.log('fixed');")"

run_patch_case "allow-mobile-test" 0 "looping triage artifact validation passed" \
  "$(make_modify_patch "mobile/test/app.test.js" "console.log('test');" "console.log('test fixed');")"

run_patch_case "allow-sidecar-python" 0 "looping triage artifact validation passed" \
  "$(make_modify_patch "sidecars/spotiflac/app.py" "def main(): pass" "def main(): return 0")"

run_patch_case "allow-multi-file-source-and-tests" 0 "looping triage artifact validation passed" \
  "$(make_modify_patch "frontend/src/lib/example.ts" "export const x = 1;" "export const x = 2;")
$(make_modify_patch "MusicHoarder.Api/Program.cs" "// api" "// api fixed")
$(make_modify_patch "MusicHoarder.Api.Tests/ExampleTests.cs" "// test" "// test fixed")"

if [[ "$failed" -ne 0 ]]; then
  echo "Looping triage validation regression tests failed: ${failed} failed, ${passed} passed" >&2
  exit 1
fi

echo "Looping triage validation regression tests passed ✓ (${passed} cases)"
