#!/usr/bin/env bash
# Regression tests for scripts/codeql-languages.sh, run against commits in a throwaway repository.
set -euo pipefail

SCRIPT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/codeql-languages.sh"
ALL='["actions","csharp","java-kotlin","javascript-typescript","python","ruby"]'

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT
cd "$tmp_dir"
# A hook or a worktree exports these, and they would point git back at the real repository.
unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE
git init -q
commit() { git -c user.name=test -c user.email=test@example.com -c commit.gpgsign=false commit -q --allow-empty -m "$1"; }
commit base
base="$(git rev-parse HEAD)"

failed=0
# check <name> <event> <base sha> <languages> <swift> [changed file...]
check() {
  local name="$1" event="$2" sha="$3" languages="$4" swift="$5" output expected
  shift 5
  git reset -q --hard "$base"
  for file in "$@"; do
    mkdir -p "$(dirname "$file")"
    echo changed > "$file"
    git add -- "$file"
  done
  commit "$name"
  expected="$(printf 'languages=%s\nswift=%s' "$languages" "$swift")"
  output="$(EVENT_NAME="$event" BASE_SHA="$sha" bash "$SCRIPT" 2> /dev/null)" || output="exit $?"
  if [[ "$output" != "$expected" ]]; then
    printf 'FAIL [%s]: expected\n%s\ngot\n%s\n' "$name" "$expected" "$output" >&2
    failed=1
  fi
}

check "docs only" pull_request "$base" '[]' false README.md
check "frontend" pull_request "$base" '["javascript-typescript"]' false frontend/src/a.svelte
check "api" pull_request "$base" '["csharp"]' false MusicHoarder.Api/A.cs
check "python and csharp" pull_request "$base" '["csharp","python"]' false sidecars/a.py Directory.Build.props
check "android" pull_request "$base" '["java-kotlin"]' false mobile/plugin/android/src/A.java
check "ios" pull_request "$base" '[]' true mobile/ios/App/A.swift
check "ruby" pull_request "$base" '["ruby"]' false mobile/scripts/a.rb
check "a file name with a newline" pull_request "$base" '["csharp"]' false $'a\nb.cs'
check "another workflow" pull_request "$base" '["actions"]' false .github/workflows/ci.yml
check "the scan itself" pull_request "$base" "$ALL" true .github/workflows/codeql.yml
check "push scans all but Swift" push "$base" "$ALL" false README.md
check "push with Swift" push "$base" "$ALL" true mobile/ios/App/A.swift
check "schedule" schedule "" "$ALL" true README.md
check "unknown base" pull_request 1111111111111111111111111111111111111111 "$ALL" true README.md
check "new branch" push 0000000000000000000000000000000000000000 "$ALL" true README.md

[ "$failed" -eq 0 ] && echo "codeql-languages: all cases passed."
