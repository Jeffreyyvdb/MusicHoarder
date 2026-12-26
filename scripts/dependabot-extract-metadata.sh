#!/usr/bin/env bash
#
# Extracts Dependabot metadata on `workflow_dispatch` runs from a verified Dependabot commit
# message and PR branch references, producing outputs compatible with `dependabot/fetch-metadata`.
#
# Fail-closed rules:
#   - `--head-ref` must start with `dependabot/<ecosystem>/...` with valid path segments.
#   - `--base-ref` must be non-empty.
#   - The commit message must contain a valid `---` ... `...` YAML metadata block starting with
#     `updated-dependencies:` and at least one dependency item with a non-empty `dependency-name`.
#   - Any malformed YAML line, unclosed quote, conflicting `dependency-group`, or unknown
#     `update-type` fails closed.
#   - Non-docker ecosystems require a valid semver `update-type`.
#   - Single-package Docker updates with an empty `update-type` (digest updates) require parseable
#     `from <prev> to <new>` version tokens in the commit message.
#
# Outputs (stdout and optional `--github-output`):
#   package-ecosystem, directory, update-type, target-branch,
#   previous-version, new-version, dependency-names, dependency-group
#
# Usage:
#   bash scripts/dependabot-extract-metadata.sh \
#     --commit-message-file <path> \
#     --head-ref <branch> \
#     --base-ref <branch> \
#     [--github-output <file>]
set -euo pipefail

COMMIT_MESSAGE_FILE=""
HEAD_REF=""
BASE_REF=""
GITHUB_OUTPUT_FILE=""

trim() {
  local s="$1"
  s="${s#"${s%%[![:space:]]*}"}"
  s="${s%"${s##*[![:space:]]}"}"
  printf '%s' "$s"
}

# Unquotes a YAML scalar (single-quoted, double-quoted, or plain).
# Prints the unquoted string on stdout and returns 0, or returns 1 on malformed quotes.
parse_yaml_scalar() {
  local raw
  raw="$(trim "$1")"
  if [ -z "$raw" ] || [ "$raw" = "~" ] || [ "$raw" = "null" ]; then
    printf ''
    return 0
  fi

  local first_char="${raw:0:1}"
  local len="${#raw}"

  if [ "$first_char" = '"' ]; then
    if [ "$len" -lt 2 ] || [ "${raw: -1}" != '"' ]; then
      return 1
    fi
    local inner="${raw:1:$((len - 2))}"
    inner="${inner//\\\"/\"}"
    inner="${inner//\\\\/\\}"
    printf '%s' "$inner"
    return 0
  fi

  if [ "$first_char" = "'" ]; then
    if [ "$len" -lt 2 ] || [ "${raw: -1}" != "'" ]; then
      return 1
    fi
    local inner="${raw:1:$((len - 2))}"
    inner="${inner//\'\'/\'}"
    printf '%s' "$inner"
    return 0
  fi

  printf '%s' "$raw"
  return 0
}

update_type_rank() {
  case "$1" in
    "") echo 0 ;;
    version-update:semver-patch) echo 1 ;;
    version-update:semver-minor) echo 2 ;;
    version-update:semver-major) echo 3 ;;
    *) echo -1 ;;
  esac
}

normalize_ecosystem() {
  case "$1" in
    github_actions) printf 'github-actions' ;;
    dotnet_sdk) printf 'dotnet-sdk' ;;
    npm_and_yarn) printf 'npm' ;;
    *) printf '%s' "$1" ;;
  esac
}

while [ "$#" -gt 0 ]; do
  case "$1" in
    --commit-message-file)
      if [ "$#" -lt 2 ]; then
        echo "error: --commit-message-file requires a file path" >&2
        exit 2
      fi
      COMMIT_MESSAGE_FILE="$2"
      shift 2
      ;;
    --head-ref)
      if [ "$#" -lt 2 ]; then
        echo "error: --head-ref requires a value" >&2
        exit 2
      fi
      HEAD_REF="$2"
      shift 2
      ;;
    --base-ref)
      if [ "$#" -lt 2 ]; then
        echo "error: --base-ref requires a value" >&2
        exit 2
      fi
      BASE_REF="$2"
      shift 2
      ;;
    --github-output)
      if [ "$#" -lt 2 ]; then
        echo "error: --github-output requires a file path" >&2
        exit 2
      fi
      GITHUB_OUTPUT_FILE="$2"
      shift 2
      ;;
    *)
      echo "error: unknown argument '$1'" >&2
      exit 2
      ;;
  esac
done

if [ -z "$COMMIT_MESSAGE_FILE" ] || [ ! -s "$COMMIT_MESSAGE_FILE" ]; then
  echo "::error::--commit-message-file must point to a non-empty file." >&2
  exit 1
fi

HEAD_REF="$(trim "$HEAD_REF")"
BASE_REF="$(trim "$BASE_REF")"

if [ -z "$BASE_REF" ]; then
  echo "::error::--base-ref is required and must be non-empty." >&2
  exit 1
fi

if [[ "$HEAD_REF" != dependabot/* ]]; then
  echo "::error::PR head ref '${HEAD_REF}' does not start with 'dependabot/'; failing closed." >&2
  exit 1
fi

rest="${HEAD_REF#dependabot/}"
IFS='/' read -r -a ref_parts <<< "$rest"
if [ "${#ref_parts[@]}" -lt 2 ]; then
  echo "::error::PR head ref '${HEAD_REF}' is missing ecosystem or update segment; failing closed." >&2
  exit 1
fi

raw_ecosystem="${ref_parts[0]}"
if [ -z "$raw_ecosystem" ]; then
  echo "::error::PR head ref '${HEAD_REF}' has an empty ecosystem segment; failing closed." >&2
  exit 1
fi
ecosystem="$(normalize_ecosystem "$raw_ecosystem")"

# Derive directory from the segments between ecosystem and the trailing dependency/group slug.
if [ "${#ref_parts[@]}" -eq 2 ]; then
  if [ -z "${ref_parts[1]}" ]; then
    echo "::error::PR head ref '${HEAD_REF}' has an empty dependency segment; failing closed." >&2
    exit 1
  fi
  directory="/"
else
  dir_joined=""
  last_idx=$((${#ref_parts[@]} - 1))
  if [ -z "${ref_parts[last_idx]}" ]; then
    echo "::error::PR head ref '${HEAD_REF}' has an empty trailing segment; failing closed." >&2
    exit 1
  fi
  for ((i = 1; i < last_idx; i++)); do
    seg="${ref_parts[i]}"
    if [ -z "$seg" ] || [ "$seg" = "." ] || [ "$seg" = ".." ]; then
      echo "::error::PR head ref '${HEAD_REF}' contains invalid directory segment '${seg}'; failing closed." >&2
      exit 1
    fi
    dir_joined="${dir_joined}/${seg}"
  done
  directory="$dir_joined"
fi

# Read commit message lines, separating prose before the YAML block from the YAML metadata block.
# A valid Dependabot metadata block starts with `---`, has `updated-dependencies:` as its first
# non-empty line, and ends with `...`.
declare -a prose_lines=()
declare -a yaml_lines=()
state="prose"
found_block=0
declare -a pending_after_sep=()

while IFS= read -r raw_line || [ -n "$raw_line" ]; do
  line="${raw_line%$'\r'}"
  if [ "$state" = "prose" ]; then
    if [ "$line" = "---" ]; then
      state="maybe_yaml"
      pending_after_sep=()
    else
      prose_lines+=("$line")
    fi
  elif [ "$state" = "maybe_yaml" ]; then
    trimmed_line="$(trim "$line")"
    if [ -z "$trimmed_line" ]; then
      pending_after_sep+=("$line")
    elif [ "$trimmed_line" = "updated-dependencies:" ] && [ "$line" = "updated-dependencies:" ]; then
      state="in_yaml"
      yaml_lines=("$line")
    else
      # Not a Dependabot metadata block (e.g. a Markdown horizontal rule in prose).
      prose_lines+=("---")
      if [ "${#pending_after_sep[@]}" -gt 0 ]; then
        prose_lines+=("${pending_after_sep[@]}")
      fi
      if [ "$line" = "---" ]; then
        pending_after_sep=()
      else
        prose_lines+=("$line")
        state="prose"
      fi
    fi
  elif [ "$state" = "in_yaml" ]; then
    if [ "$line" = "..." ]; then
      found_block=1
      state="after_yaml"
    else
      yaml_lines+=("$line")
    fi
  fi
done < "$COMMIT_MESSAGE_FILE"

if [ "$found_block" -ne 1 ]; then
  echo "::error::Verified Dependabot commit message lacks a terminated YAML 'updated-dependencies:' metadata block ('---' ... '...'); failing closed." >&2
  exit 1
fi

# Reject multi-directory updates (Dependabot writes "across N directories" with N > 1).
for pline in "${prose_lines[@]}"; do
  if [[ "$pline" =~ across[[:space:]]+([0-9]+)[[:space:]]+directories ]] && [ "${BASH_REMATCH[1]}" -gt 1 ]; then
    echo "::error::Multi-directory Dependabot update detected ('across ${BASH_REMATCH[1]} directories'); failing closed." >&2
    exit 1
  fi
done

# Strictly parse `updated-dependencies:` sequence of flat key/value mappings.
declare -a dep_names=()
declare -a dep_versions=()
declare -a dep_update_types=()
declare -a dep_groups=()

cur_idx=-1
cur_name=""
cur_version=""
cur_update_type=""
cur_group=""

flush_dep() {
  if [ "$cur_idx" -lt 0 ]; then
    return 0
  fi
  if [ -z "$cur_name" ]; then
    echo "::error::Dependabot YAML metadata entry #$((cur_idx + 1)) is missing 'dependency-name'; failing closed." >&2
    exit 1
  fi
  dep_names+=("$cur_name")
  dep_versions+=("$cur_version")
  dep_update_types+=("$cur_update_type")
  dep_groups+=("$cur_group")
}

record_field() {
  local key="$1"
  local raw_val="$2"
  local val=""
  if ! val="$(parse_yaml_scalar "$raw_val")"; then
    echo "::error::Malformed quoted YAML scalar for '${key}' in Dependabot metadata block; failing closed." >&2
    exit 1
  fi
  case "$key" in
    dependency-name) cur_name="$val" ;;
    dependency-version) cur_version="$val" ;;
    update-type) cur_update_type="$val" ;;
    dependency-group) cur_group="$val" ;;
    dependency-type|directory|package-ecosystem) ;;
    *)
      # Ignore unknown flat metadata keys only if they are simple scalars (already validated above).
      ;;
  esac
}

for ((i = 1; i < ${#yaml_lines[@]}; i++)); do
  yline="${yaml_lines[i]}"
  ytrimmed="$(trim "$yline")"
  [ -n "$ytrimmed" ] || continue
  [[ "$ytrimmed" == \#* ]] && continue

  if [[ "$yline" =~ ^-[[:space:]]+([a-z][a-z0-9-]*):([[:space:]]*(.*))?$ ]]; then
    flush_dep
    cur_idx=$((cur_idx + 1))
    cur_name=""
    cur_version=""
    cur_update_type=""
    cur_group=""
    record_field "${BASH_REMATCH[1]}" "${BASH_REMATCH[3]:-}"
  elif [[ "$yline" =~ ^[[:space:]]+([a-z][a-z0-9-]*):([[:space:]]*(.*))?$ ]]; then
    if [ "$cur_idx" -lt 0 ]; then
      echo "::error::Unexpected indented key '${BASH_REMATCH[1]}' before first dependency item in YAML metadata; failing closed." >&2
      exit 1
    fi
    record_field "${BASH_REMATCH[1]}" "${BASH_REMATCH[3]:-}"
  else
    echo "::error::Malformed line in Dependabot YAML metadata block: '${yline}'; failing closed." >&2
    exit 1
  fi
done
flush_dep

if [ "${#dep_names[@]}" -eq 0 ]; then
  echo "::error::Dependabot YAML metadata block contains no 'updated-dependencies' entries; failing closed." >&2
  exit 1
fi

# Aggregate dependency-names, dependency-group, and highest-impact update-type.
dependency_names=""
dependency_group=""
update_type=""
max_rank=0

for ((i = 0; i < ${#dep_names[@]}; i++)); do
  if [ "$i" -eq 0 ]; then
    dependency_names="${dep_names[i]}"
  else
    dependency_names="${dependency_names}, ${dep_names[i]}"
  fi

  g="${dep_groups[i]}"
  if [ -n "$g" ]; then
    if [ -z "$dependency_group" ]; then
      dependency_group="$g"
    elif [ "$dependency_group" != "$g" ]; then
      echo "::error::Conflicting dependency-group values ('${dependency_group}' vs '${g}') in Dependabot metadata; failing closed." >&2
      exit 1
    fi
  fi

  ut="${dep_update_types[i]}"
  rank="$(update_type_rank "$ut")"
  if [ "$rank" -lt 0 ]; then
    echo "::error::Unrecognized update-type '${ut}' in Dependabot metadata; failing closed." >&2
    exit 1
  fi
  if [ "$rank" -gt "$max_rank" ]; then
    max_rank="$rank"
    update_type="$ut"
  fi
done

# Non-docker ecosystems must declare a valid semver update-type.
if [ "$ecosystem" != "docker" ] && [ -z "$update_type" ]; then
  echo "::error::Missing required 'update-type' in Dependabot metadata for non-docker ecosystem '${ecosystem}'; failing closed." >&2
  exit 1
fi

# Extract previous-version and new-version for single-package (non-grouped) updates.
previous_version=""
new_version=""
if [ "${#dep_names[@]}" -eq 1 ] && [ -z "$dependency_group" ]; then
  # shellcheck disable=SC2016 # backticks are literal Markdown characters in commit prose
  from_to_re='from[[:space:]]+`?([^[:space:]`]+)`?[[:space:]]+to[[:space:]]+`?([^[:space:]`]+)`?'
  for pline in "${prose_lines[@]}"; do
    if [[ "$pline" =~ $from_to_re ]]; then
      previous_version="${BASH_REMATCH[1]}"
      new_version="${BASH_REMATCH[2]}"
      previous_version="${previous_version%\`}"
      previous_version="${previous_version#\`}"
      new_version="${new_version%.}"
      new_version="${new_version%,}"
      new_version="${new_version%\`}"
      new_version="${new_version#\`}"
      break
    fi
  done

  if [ -z "$new_version" ] && [ -n "${dep_versions[0]}" ] && [ -n "$update_type" ]; then
    new_version="${dep_versions[0]}"
  fi

  if [ "$ecosystem" = "docker" ] && [ -z "$update_type" ]; then
    if [ -z "$previous_version" ] || [ -z "$new_version" ]; then
      echo "::error::Single-package Docker digest update is missing 'from <prev> to <new>' versions in commit message; failing closed." >&2
      exit 1
    fi
  fi
fi

emit_kv() {
  local key="$1"
  local val="$2"
  printf '%s=%s\n' "$key" "$val"
  if [ -n "$GITHUB_OUTPUT_FILE" ]; then
    printf '%s=%s\n' "$key" "$val" >> "$GITHUB_OUTPUT_FILE"
  fi
}

emit_kv "package-ecosystem" "$ecosystem"
emit_kv "directory" "$directory"
emit_kv "update-type" "$update_type"
emit_kv "target-branch" "$BASE_REF"
emit_kv "previous-version" "$previous_version"
emit_kv "new-version" "$new_version"
emit_kv "dependency-names" "$dependency_names"
emit_kv "dependency-group" "$dependency_group"
