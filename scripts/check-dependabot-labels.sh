#!/usr/bin/env bash
#
# Guards .github/dependabot.yml against referencing labels that are not declared in
# .github/labels.json. GitHub silently drops any Dependabot label that does not exist on the
# repository, so every Dependabot label must be codified in the manifest synced to GitHub.
#
# Usage:
#   bash scripts/check-dependabot-labels.sh [dependabot-file] [labels-file]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DEPENDABOT_FILE="${1:-$ROOT/.github/dependabot.yml}"
LABELS_FILE="${2:-$ROOT/.github/labels.json}"

if ! command -v jq >/dev/null 2>&1; then
  echo "::error::jq is required on PATH"
  exit 1
fi

if [ ! -f "$DEPENDABOT_FILE" ]; then
  echo "::error::Dependabot config not found: $DEPENDABOT_FILE"
  exit 1
fi

if [ ! -f "$LABELS_FILE" ]; then
  echo "::error::Labels manifest not found: $LABELS_FILE"
  exit 1
fi

rel_dependabot="${DEPENDABOT_FILE#"$ROOT"/}"
rel_labels="${LABELS_FILE#"$ROOT"/}"

if ! jq -e '
  type == "array"
  and all(.[];
    type == "object"
    and (.name | type == "string" and length > 0)
    and (.color | type == "string" and test("^[0-9a-fA-F]{6}$"))
    and (.description | type == "string")
  )
  and ((map(.name | ascii_downcase) | length) == (map(.name | ascii_downcase) | unique | length))
' "$LABELS_FILE" >/dev/null 2>&1; then
  echo "::error file=${rel_labels}::Labels manifest must be a JSON array of unique {name, color (6 hex chars), description} objects."
  exit 1
fi

trim() {
  REPLY="$1"
  REPLY="${REPLY#"${REPLY%%[![:space:]]*}"}"
  REPLY="${REPLY%"${REPLY##*[![:space:]]}"}"
}

leading_spaces() {
  local s="$1"
  local rest="${s#"${s%%[^ ]*}"}"
  REPLY=$(( ${#s} - ${#rest} ))
}

# Strip an optional YAML inline comment (# preceded by whitespace when outside quotes)
# and unwrap matching single or double quotes.
parse_scalar() {
  local raw="$1"
  trim "$raw"
  raw="$REPLY"

  if [[ "$raw" == \'* ]]; then
    raw="${raw#\'}"
    raw="${raw%%\'*}"
    REPLY="$raw"
    return
  fi

  if [[ "$raw" == \"* ]]; then
    raw="${raw#\"}"
    raw="${raw%%\"*}"
    REPLY="$raw"
    return
  fi

  # Unquoted scalar: strip `#` comment.
  raw="${raw%%#*}"
  trim "$raw"
}

declare -A declared_labels=()
while IFS= read -r label_name; do
  declared_labels["$label_name"]=1
done < <(jq -r '.[].name' "$LABELS_FILE")

declare -A seen_dependabot_labels=()
dependabot_labels=()
in_labels=0
labels_indent=-1
in_block_scalar=0
block_scalar_indent=-1

add_label() {
  local lbl="$1"
  [ -n "$lbl" ] || return
  if [ -z "${seen_dependabot_labels["$lbl"]+x}" ]; then
    seen_dependabot_labels["$lbl"]=1
    dependabot_labels+=("$lbl")
  fi
}

while IFS= read -r line || [ -n "$line" ]; do
  line="${line%$'\r'}"
  trim "$line"
  stripped="$REPLY"

  if [ -z "$stripped" ] || [[ "$stripped" == \#* ]]; then
    continue
  fi

  leading_spaces "$line"
  indent="$REPLY"

  if [ "$in_block_scalar" -eq 1 ]; then
    if [ "$indent" -gt "$block_scalar_indent" ]; then
      continue
    fi
    in_block_scalar=0
    block_scalar_indent=-1
  fi

  if [ "$in_labels" -eq 1 ]; then
    if [ "$indent" -gt "$labels_indent" ] && [[ "$stripped" =~ ^-[[:space:]]+(.+)$ ]]; then
      parse_scalar "${BASH_REMATCH[1]}"
      add_label "$REPLY"
      continue
    elif [ "$indent" -eq "$labels_indent" ] && [[ "$stripped" =~ ^-[[:space:]]+(.+)$ ]]; then
      parse_scalar "${BASH_REMATCH[1]}"
      add_label "$REPLY"
      continue
    else
      in_labels=0
      labels_indent=-1
    fi
  fi

  if [[ "$stripped" =~ ^labels:[[:space:]]*(.*)$ ]]; then
    rhs="${BASH_REMATCH[1]}"
    trim "${rhs%%#*}"
    rhs="$REPLY"
    if [ -z "$rhs" ]; then
      in_labels=1
      labels_indent="$indent"
    elif [[ "$rhs" =~ ^\[(.*)\]$ ]]; then
      inner="${BASH_REMATCH[1]}"
      trim "$inner"
      inner="$REPLY"
      if [ -n "$inner" ]; then
        IFS=',' read -r -a flow_items <<< "$inner"
        for item in "${flow_items[@]}"; do
          parse_scalar "$item"
          add_label "$REPLY"
        done
      fi
    fi
    continue
  fi

  no_comment="${stripped%%#*}"
  trim "$no_comment"
  if [[ "$REPLY" =~ :[[:space:]]*[\|\>][+-]?[0-9]*$ ]]; then
    in_block_scalar=1
    block_scalar_indent="$indent"
  fi
done < "$DEPENDABOT_FILE"

if [ "${#dependabot_labels[@]}" -eq 0 ]; then
  echo "::error file=${rel_dependabot}::No labels found in ${rel_dependabot}"
  exit 1
fi

fail=0
for lbl in "${dependabot_labels[@]}"; do
  if [ -z "${declared_labels["$lbl"]+x}" ]; then
    echo "::error file=${rel_dependabot}::Dependabot label '${lbl}' is not declared in ${rel_labels}. Add it to ${rel_labels} so GitHub does not drop it on Dependabot PRs."
    fail=1
  fi
done

if [ "$fail" -ne 0 ]; then
  exit 1
fi

echo "Dependabot labels check passed ✓ (${#dependabot_labels[@]} labels declared in ${rel_labels})"
