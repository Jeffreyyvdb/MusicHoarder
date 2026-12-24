#!/usr/bin/env bash
#
# Guards the Aspire-generated deploy composes against silent drift from the AppHost.
#
# All three deploy composes are COMMITTED, generated artifacts (DEPLOY_TARGET picks the shape):
#   MusicHoarder.AppHost/aspire-output/docker-compose.yaml          swarm    musichoarder.app (Dokploy stack)
#   MusicHoarder.AppHost/aspire-output-preview/docker-compose.yaml  compose  per-PR previews
#   docker-compose.yml                                              selfhost published self-host template
# None is regenerated at deploy time, so when the AppHost gains an env mapping but a file isn't
# regenerated, that container never receives the setting — how AI lyrics transcription shipped invisible.
#
# This is a PRESENCE check (not a regenerate-and-diff, which is fragile against Aspire CLI/output
# formatting churn): every env KEY the AppHost declares must appear in each generated compose that
# should carry it. Per-target shapers intentionally add/drop a few keys; those are listed below.
#
# Fix on failure: regenerate and commit the affected compose —
#   aspire publish -o MusicHoarder.AppHost/aspire-output --non-interactive                                  # swarm
#   DEPLOY_TARGET=compose  aspire publish -o MusicHoarder.AppHost/aspire-output-preview --non-interactive   # preview
#   DEPLOY_TARGET=selfhost aspire publish -o /tmp/sh && cp /tmp/sh/docker-compose.yaml docker-compose.yml   # self-host
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
APPHOST="$ROOT/MusicHoarder.AppHost/AppHost.cs"
COMPOSE_EXT="$ROOT/MusicHoarder.AppHost/ComposeFileExtensions.cs"
PROD_COMPOSE="$ROOT/MusicHoarder.AppHost/aspire-output/docker-compose.yaml"
PREVIEW_COMPOSE="$ROOT/MusicHoarder.AppHost/aspire-output-preview/docker-compose.yaml"
SELFHOST_COMPOSE="$ROOT/docker-compose.yml"

for f in "$APPHOST" "$COMPOSE_EXT" "$PROD_COMPOSE" "$PREVIEW_COMPOSE" "$SELFHOST_COMPOSE"; do
  [ -f "$f" ] || { echo "::error::expected file not found: $f"; exit 1; }
done

fail=0

# Per-service env key extraction from AppHost.cs and ComposeFileExtensions.cs.
# All helpers use POSIX awk (no GNU-only flags or extensions) so the script runs identically on
# ubuntu-latest and macOS.

# Extract `.WithEnvironment("Key", ...)` from `var <service> = ... ;` in AppHost.cs.
extract_apphost_static_keys() {
  local service="$1" file="$2"
  awk -v svc="$service" '
    {
      sub(/\r$/, "")
      if (!in_block && $0 ~ "^[[:space:]]*var[[:space:]]+" svc "[[:space:]]*=") {
        in_block = 1
      }
      if (!in_block) next
      if ($0 ~ /^[[:space:]]*\/\//) next

      rest = $0
      while (match(rest, /\.WithEnvironment\("[^"]+"/)) {
        chunk = substr(rest, RSTART, RLENGTH)
        sub(/^\.WithEnvironment\("/, "", chunk)
        sub(/"$/, "", chunk)
        print chunk
        rest = substr(rest, RSTART + RLENGTH)
      }

      if ($0 ~ /;[[:space:]]*(\/\/.*)?$/) {
        in_block = 0
      }
    }
  ' "$file"
}

# Extract `context.EnvironmentVariables["Key"]` from `<service>.WithEnvironment(context => { ... });`.
extract_apphost_dynamic_keys() {
  local service="$1" file="$2"
  awk -v svc="$service" '
    {
      sub(/\r$/, "")
      if (!in_block && $0 ~ "^[[:space:]]*" svc "\\.WithEnvironment\\([[:space:]]*[A-Za-z_][A-Za-z0-9_]*[[:space:]]*=>") {
        in_block = 1
        seen_brace = 0
        depth = 0
      }
      if (!in_block) next
      if ($0 ~ /^[[:space:]]*\/\//) next

      rest = $0
      while (match(rest, /\.EnvironmentVariables\["[^"]+"\]/)) {
        chunk = substr(rest, RSTART, RLENGTH)
        sub(/^\.EnvironmentVariables\["/, "", chunk)
        sub(/"\]$/, "", chunk)
        print chunk
        rest = substr(rest, RSTART + RLENGTH)
      }

      tmp = $0
      n_open = gsub(/\{/, "{", tmp)
      n_close = gsub(/\}/, "}", tmp)
      if (n_open > 0) seen_brace = 1
      depth += n_open - n_close
      if (seen_brace && depth <= 0) {
        in_block = 0
      }
    }
  ' "$file"
}

# Extract bracket-indexed `<service>.Environment["Key"]` or
# `file.Services["<service>"].Environment["Key"]` assignments from ComposeFileExtensions.cs.
# Matching only bracket indexers (`[...]`) intentionally excludes `.Environment.Remove(...)` calls.
extract_compose_ext_indexer_keys() {
  local service="$1" file="$2"
  awk -v svc="$service" '
    BEGIN {
      pat = "((^|[^A-Za-z0-9_.])" svc "|file\\.Services\\[\"" svc "\"\\])\\.Environment\\[\"[^\"]+\"\\]"
    }
    {
      sub(/\r$/, "")
      if ($0 ~ /^[[:space:]]*\/\//) next

      rest = $0
      while (match(rest, pat)) {
        chunk = substr(rest, RSTART, RLENGTH)
        sub(/^.*\.Environment\["/, "", chunk)
        sub(/"\]$/, "", chunk)
        print chunk
        rest = substr(rest, RSTART + RLENGTH)
      }
    }
  ' "$file"
}

# Extract `["Key"] = ...` entries from `Environment = new() { ... }` in AddStreamingFlacSidecar.
extract_spotiflac_env_keys() {
  local file="$1"
  awk '
    {
      sub(/\r$/, "")
      if (!in_method && $0 ~ /AddStreamingFlacSidecar\(/) {
        in_method = 1
      }
      if (!in_method) next

      if (!in_env && $0 ~ /Environment[[:space:]]*=[[:space:]]*new/) {
        in_env = 1
        seen_brace = 0
        depth = 0
      }
      if (!in_env) next

      if ($0 !~ /^[[:space:]]*\/\//) {
        rest = $0
        while (match(rest, /\["[^"]+"\][[:space:]]*=/)) {
          chunk = substr(rest, RSTART, RLENGTH)
          sub(/^\["/, "", chunk)
          sub(/"\][[:space:]]*=$/, "", chunk)
          print chunk
          rest = substr(rest, RSTART + RLENGTH)
        }
      }

      tmp = $0
      n_open = gsub(/\{/, "{", tmp)
      n_close = gsub(/\}/, "}", tmp)
      if (n_open > 0) seen_brace = 1
      depth += n_open - n_close
      if (seen_brace && depth <= 0) {
        in_env = 0
        in_method = 0
      }
    }
  ' "$file"
}

require_nonempty_keys() {
  local service="$1" keys="$2"
  if [ -z "$keys" ]; then
    echo "::error::extracted zero declared env keys for service '${service}'; check extraction patterns against AppHost.cs and ComposeFileExtensions.cs"
    exit 1
  fi
}

api_keys="$(
  {
    extract_apphost_static_keys "api" "$APPHOST"
    extract_apphost_dynamic_keys "api" "$APPHOST"
    extract_compose_ext_indexer_keys "api" "$COMPOSE_EXT"
  } | sort -u
)"

frontend_keys="$(
  {
    extract_apphost_static_keys "frontend" "$APPHOST"
    extract_apphost_dynamic_keys "frontend" "$APPHOST"
    extract_compose_ext_indexer_keys "frontend" "$COMPOSE_EXT"
  } | sort -u
)"

spotiflac_keys="$(
  {
    extract_spotiflac_env_keys "$COMPOSE_EXT"
    extract_compose_ext_indexer_keys "spotiflac" "$COMPOSE_EXT"
    extract_compose_ext_indexer_keys "sidecar" "$COMPOSE_EXT"
  } | sort -u
)"

postgres_keys="$(
  extract_compose_ext_indexer_keys "postgres" "$COMPOSE_EXT" | sort -u
)"

require_nonempty_keys "api" "$api_keys"
require_nonempty_keys "frontend" "$frontend_keys"
require_nonempty_keys "spotiflac" "$spotiflac_keys"
require_nonempty_keys "postgres" "$postgres_keys"

# Keys a per-target shaper intentionally adds or drops, scoped per service:
API_PREVIEW_ONLY="MusicEnricher__AutoStartPipeline Spotify__WishlistSyncIntervalMinutes"  # ConfigureForPreview only
API_SELFHOST_ONLY="Spotify__OAuthRedirectBaseUrl PUID PGID"                               # ConfigureForSelfHost only
API_SELFHOST_DROPS="MusicEnricher__DemoMediaDirectory Spotify__OAuthRelayUrl Spotify__OAuthStateSigningKey"
FRONTEND_SWARM_ONLY="SHUTDOWN_TIMEOUT KEPT_BUILDS_DIR"                                    # ConfigureForSwarm only
FRONTEND_SELFHOST_DROPS="SPOTIFY_OAUTH_STATE_SIGNING_KEY SPOTIFY_RETURN_ORIGIN_ALLOWLIST"

# extract_compose_service_env_keys <compose-file> <service>
# Prints one env key per line from `services.<service>.environment`.
# Supports mapping (`KEY: "value"`) and list (`- KEY=value` / `- KEY`) forms, strips CR, and
# ignores blank lines and comments.
# Exit codes: 0 = ok, 2 = missing service block, 3 = missing environment: section.
extract_compose_service_env_keys() {
  local compose="$1" service="$2"
  awk -v target="$service" '
    BEGIN {
      state = 0
      services_indent = -1
      svc_indent = -1
      prop_indent = -1
      found_service = 0
      found_env = 0
    }
    {
      sub(/\r$/, "")
      if ($0 ~ /^[[:space:]]*$/ || $0 ~ /^[[:space:]]*#/) next

      match($0, /^ */)
      indent = RLENGTH
      trimmed = substr($0, indent + 1)

      if (state == 0) {
        if (indent == 0 && trimmed ~ /^services:[[:space:]]*(#.*)?$/) {
          state = 1
          services_indent = indent
          svc_indent = -1
        }
        next
      }

      if (state == 1) {
        if (indent <= services_indent) {
          state = 0
          next
        }
        if (svc_indent == -1) svc_indent = indent
        if (indent == svc_indent && trimmed ~ ("^" target ":[[:space:]]*(#.*)?$")) {
          found_service = 1
          state = 2
          prop_indent = -1
        }
        next
      }

      if (state == 2) {
        if (indent <= svc_indent) exit
        if (prop_indent == -1) prop_indent = indent
        if (indent == prop_indent && trimmed ~ /^environment:[[:space:]]*((\{\}|\[\])[[:space:]]*)?(#.*)?$/) {
          found_env = 1
          if (trimmed ~ /^environment:[[:space:]]*(\{\}|\[\])/) exit
          state = 3
        }
        next
      }

      if (state == 3) {
        if (indent <= prop_indent) exit

        if (trimmed ~ /^-[[:space:]]+/) {
          entry = trimmed
          sub(/^-[[:space:]]+/, "", entry)
          q = substr(entry, 1, 1)
          if (q == "\"" || q == "\047") {
            entry = substr(entry, 2)
            eq = index(entry, "=")
            qc = index(entry, q)
            if (eq > 0 && (qc == 0 || eq < qc)) {
              key = substr(entry, 1, eq - 1)
            } else if (qc > 0) {
              key = substr(entry, 1, qc - 1)
            } else {
              key = entry
            }
          } else {
            eq = index(entry, "=")
            if (eq > 0) {
              key = substr(entry, 1, eq - 1)
            } else {
              key = entry
              sub(/[[:space:]]*(#.*)?$/, "", key)
            }
          }
          if (key != "") print key
        } else if (match(trimmed, /^["\047]?[A-Za-z_][A-Za-z0-9_.-]*["\047]?[[:space:]]*:/)) {
          key = substr(trimmed, RSTART, RLENGTH)
          sub(/[[:space:]]*:$/, "", key)
          gsub(/^["\047]|["\047]$/, "", key)
          if (key != "") print key
        }
      }
    }
    END {
      if (!found_service) exit 2
      if (!found_env) exit 3
    }
  ' "$compose"
}

# check_generated <compose> <label> <service> <expected-keys> <skip-keys>
check_generated() {
  local compose="$1" label="$2" service="$3" expected_keys="$4" skip="$5"
  local service_keys key rc=0
  local missing=()

  service_keys="$(extract_compose_service_env_keys "$compose" "$service")" || rc=$?
  if [ "$rc" -eq 2 ]; then
    fail=1
    echo "::error file=${compose}::${label} is missing service '${service}'"
    echo ""
    return 0
  elif [ "$rc" -eq 3 ]; then
    fail=1
    echo "::error file=${compose}::${label} service '${service}' is missing an environment: section"
    echo ""
    return 0
  elif [ "$rc" -ne 0 ]; then
    fail=1
    echo "::error file=${compose}::failed to parse service '${service}' in ${label} (exit ${rc})"
    echo ""
    return 0
  fi

  while IFS= read -r key; do
    [ -n "$key" ] || continue
    case " $skip " in *" $key "*) continue ;; esac
    grep -qxF "$key" <<< "$service_keys" || missing+=("$key")
  done <<< "$expected_keys"

  if [ "${#missing[@]}" -gt 0 ]; then
    fail=1
    echo "::error file=${compose}::${label} service '${service}' is out of sync with the AppHost — missing env mappings:"
    printf '  - %s\n' "${missing[@]}"
    echo "  Fix: regenerate it (see the header of this script) and commit."
    echo ""
  fi
}

check_generated "$PROD_COMPOSE"     "aspire-output (swarm/prod)"        "api"       "$api_keys"       "$API_PREVIEW_ONLY $API_SELFHOST_ONLY"
check_generated "$PROD_COMPOSE"     "aspire-output (swarm/prod)"        "frontend"  "$frontend_keys"  ""
check_generated "$PROD_COMPOSE"     "aspire-output (swarm/prod)"        "postgres"  "$postgres_keys"  ""
check_generated "$PROD_COMPOSE"     "aspire-output (swarm/prod)"        "spotiflac" "$spotiflac_keys" ""

check_generated "$PREVIEW_COMPOSE"  "aspire-output-preview (preview)"   "api"       "$api_keys"       "$API_SELFHOST_ONLY"
check_generated "$PREVIEW_COMPOSE"  "aspire-output-preview (preview)"   "frontend"  "$frontend_keys"  "$FRONTEND_SWARM_ONLY"
check_generated "$PREVIEW_COMPOSE"  "aspire-output-preview (preview)"   "postgres"  "$postgres_keys"  ""

check_generated "$SELFHOST_COMPOSE" "docker-compose.yml (self-host)"    "api"       "$api_keys"       "$API_PREVIEW_ONLY $API_SELFHOST_DROPS"
check_generated "$SELFHOST_COMPOSE" "docker-compose.yml (self-host)"    "frontend"  "$frontend_keys"  "$FRONTEND_SWARM_ONLY $FRONTEND_SELFHOST_DROPS"
check_generated "$SELFHOST_COMPOSE" "docker-compose.yml (self-host)"    "postgres"  "$postgres_keys"  ""
check_generated "$SELFHOST_COMPOSE" "docker-compose.yml (self-host)"    "spotiflac" "$spotiflac_keys" ""

# The prod stack must bind its rclone-backed paths straight from the host (BindStorageHostPaths in
# ComposeFileExtensions.cs). A named volume or nested mount there brings back stale-bind ENOENT on
# every deploy, or puts the content store on an empty local volume.
for var in DOWNLOADS_HOST_PATH SYNCED_SOURCE_HOST_PATH DESTINATION_HOST_PATH; do
  grep -qF "\${${var}:?" "$PROD_COMPOSE" || {
    echo "::error file=$PROD_COMPOSE::prod compose does not bind the required \${${var}:?...} host path; regenerate it (DEPLOY_TARGET=swarm)"
    fail=1
  }
done
for name in musichoarder-downloads musichoarder-content musichoarder-synced-source; do
  if grep -qE "^[[:space:]]+(source: \"${name}\"|${name}:)" "$PROD_COMPOSE"; then
    echo "::error file=$PROD_COMPOSE::prod compose still uses the named volume ${name}; regenerate it (DEPLOY_TARGET=swarm)"
    fail=1
  fi
done

if [ "$fail" -ne 0 ]; then
  exit 1
fi

echo "compose drift check passed ✓"
echo "  - all three generated composes carry their AppHost-declared env keys"
echo "  - the prod compose binds its storage host paths directly"
