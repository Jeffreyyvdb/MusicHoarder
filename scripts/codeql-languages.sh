#!/usr/bin/env bash
#
# Prints which languages CodeQL has to scan, for codeql.yml's `changes` job, as two GITHUB_OUTPUT
# lines: `languages` (a JSON array for the matrix) and `swift` (its own macOS job).
#
# A pull request scans a language only when it changes a file CodeQL reads for that language. Every
# other event scans the lot, except that Swift, 20 minutes on a scarce macOS runner, also follows the
# changed files on a push to main. When the changed files cannot be worked out, everything is scanned.
#
# Usage:
#   EVENT_NAME=pull_request BASE_SHA=<sha> bash scripts/codeql-languages.sh
set -euo pipefail

ALL=(actions csharp java-kotlin javascript-typescript python ruby)
declare -A wanted=()
swift=false

everything() {
  echo "$1; scanning every language." >&2
  for language in "${ALL[@]}"; do wanted[$language]=1; done
  swift=true
}

select_from() {
  local file
  while IFS= read -r -d '' file; do
    case "$file" in
      .github/workflows/codeql.yml | scripts/codeql-languages.sh)
        everything "The scan itself changed"
        return
        ;;
    esac
    case "$file" in
      .github/* | action.yml | */action.yml | action.yaml | */action.yaml) wanted[actions]=1 ;;
    esac
    case "$file" in
      *.cs | *.csproj | *.cshtml | *.razor | *.props | *.targets | *.sln | *.slnx | *.config | global.json | *appsettings*.json)
        wanted[csharp]=1
        ;;
    esac
    case "$file" in
      *.java | *.kt | *.kts | *.gradle | *.properties | mobile/android/* | mobile/plugin/android/*) wanted[java-kotlin]=1 ;;
    esac
    case "$file" in
      *.js | *.jsx | *.mjs | *.cjs | *.ts | *.tsx | *.mts | *.cts | *.svelte | *.vue | *.html | *.htm | */package.json | */tsconfig*.json)
        wanted[javascript-typescript]=1
        ;;
    esac
    case "$file" in
      *.py | *.pyi | *requirements*.txt | pyproject.toml | */pyproject.toml) wanted[python]=1 ;;
    esac
    case "$file" in
      *.rb | *.erb | *.gemspec | *.podspec | *Gemfile* | *Podfile* | *Rakefile | *Fastfile) wanted[ruby]=1 ;;
    esac
    case "$file" in
      mobile/ios/* | mobile/plugin/ios/* | mobile/plugin/Package.swift | mobile/plugin/package.json | \
        mobile/package.json | mobile/bun.lock | mobile/bunfig.toml | mobile/capacitor.config.ts | \
        mobile/scripts/prepare-www.mjs | *.swift | .github/actions/setup-bun-cached/*)
        swift=true
        ;;
    esac
  done
}

case "${EVENT_NAME:-}" in
  pull_request | push)
    changed_files="$(mktemp)"
    trap 'rm -f "$changed_files"' EXIT
    if [[ -n "${BASE_SHA:-}" && ! "$BASE_SHA" =~ ^0+$ ]] &&
      git -c core.quotepath=false diff --no-renames --name-only -z "${BASE_SHA}...HEAD" > "$changed_files"; then
      select_from < "$changed_files"
    else
      everything "The changed files are unknown"
    fi
    if [ "$EVENT_NAME" = push ]; then
      for language in "${ALL[@]}"; do wanted[$language]=1; done
    fi
    ;;
  *) everything "Event '${EVENT_NAME:-}'" ;;
esac

languages=()
for language in "${ALL[@]}"; do
  if [[ -n "${wanted[$language]:-}" ]]; then languages+=("$language"); fi
done
json="$(printf '%s\n' "${languages[@]}" | jq -Rnc '[inputs | select(length > 0)]')"

printf 'languages=%s\nswift=%s\n' "$json" "$swift"
