#!/usr/bin/env bash
# Evaluates NUL-delimited repository-relative paths (from stdin or a single file argument)
# against a default-deny allowlist of deployable Aspire / container build inputs.
#
# Used by `.github/workflows/aspire-deploy.yml` (`gate` job) with
# `git -c core.quotepath=false diff --no-renames --name-only -z`.
#
# Exit codes:
#   0  At least one changed path is a deployable input (prints the first matching path to stdout).
#   1  No changed path is a deployable input (skip deploy).
#   2  Usage or input error.
set -euo pipefail

is_deployable_path() {
  local file="$1"

  # Explicit frontend script build inputs that must override the `frontend/scripts/*` exclusion
  # (mirrors `!scripts/offline-build.ts` and `!scripts/usage/control-names.ts` in `frontend/.dockerignore`).
  case "$file" in
    frontend/scripts/offline-build.ts|frontend/scripts/usage/control-names.ts)
      return 0
      ;;
    # Served as they are, also the ones named *.md.
    frontend/static/*)
      return 0
      ;;
  esac

  # Explicit exclusions inside otherwise-deployable directories.
  case "$file" in
    MusicHoarder.AppHost/aspire-output-preview/*)
      return 1
      ;;
    frontend/*.md|\
    frontend/*.test.ts|\
    frontend/src/test-setup.ts|\
    frontend/vitest.config.ts|\
    frontend/oxlint/*|\
    frontend/.oxlintrc.json|\
    frontend/.oxfmtrc.json|\
    frontend/.releaserc|\
    frontend/components.json|\
    frontend/.vscode/*|\
    frontend/.cursor/*|\
    frontend/.opencode/*|\
    frontend/.mcp.json|\
    frontend/.gitignore|\
    frontend/scripts/*)
      return 1
      ;;
  esac

  # Default-deny allowlist of real container and deploy inputs.
  case "$file" in
    # API base image inputs
    Dockerfile.api-base|docker/api-entrypoint.sh|.dockerignore)
      return 0
      ;;
    # API and Aspire inputs
    MusicHoarder.Api/*|\
    MusicHoarder.ServiceDefaults/*|\
    MusicHoarder.AppHost/*|\
    Directory.Build.props|\
    global.json|\
    nuget.config|\
    .config/dotnet-tools.json|\
    aspire.config.json)
      return 0
      ;;
    # Frontend inputs (including frontend/Dockerfile, frontend/.dockerignore, frontend/release-notes/*)
    frontend/*)
      return 0
      ;;
    # Sidecar runtime inputs (mirrors COPY lines in sidecars/spotiflac/Dockerfile)
    sidecars/spotiflac/Dockerfile|\
    sidecars/spotiflac/requirements.txt|\
    sidecars/spotiflac/app.py)
      return 0
      ;;
    # Deploy workflow and build helpers
    .github/workflows/aspire-deploy.yml|\
    .github/actions/setup-dotnet-cached/*|\
    scripts/build-provenance.sh)
      return 0
      ;;
    *)
      return 1
      ;;
  esac
}

check_stream() {
  local file
  while IFS= read -r -d '' file; do
    [[ -n "$file" ]] || continue
    if is_deployable_path "$file"; then
      printf '%s\n' "$file"
      return 0
    fi
  done
  return 1
}

if [[ "$#" -gt 1 ]]; then
  echo "usage: $0 [nul-delimited-paths-file]" >&2
  exit 2
fi

if [[ "$#" -eq 1 ]]; then
  if [[ ! -r "$1" ]]; then
    echo "error: cannot read input file: $1" >&2
    exit 2
  fi
  check_stream < "$1"
else
  check_stream
fi
