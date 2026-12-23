#!/usr/bin/env bash
# Audits or applies GitHub repository labels declared in .github/labels.json.
#
# Creates missing labels and updates drifted colors or descriptions idempotently without
# deleting unmanaged repository labels (such as GitHub defaults, `preview`, or `looping`).
#
# Usage:
#   bash scripts/sync-labels.sh --check   # Read-only diff against live GitHub labels
#   bash scripts/sync-labels.sh --apply   # Create or update managed labels from .github/labels.json
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
LABELS_FILE="${LABELS_FILE:-$ROOT/.github/labels.json}"
REPO="${REPO:-Jeffreyyvdb/MusicHoarder}"
API_ENDPOINT="repos/${REPO}/labels"

usage() {
  cat <<'EOF'
Usage: bash scripts/sync-labels.sh [--check | --apply]

Options:
  --check   Compare live GitHub labels against .github/labels.json (read-only).
  --apply   Create missing labels and update drifted labels from .github/labels.json.
  -h, --help
            Show this help message.

Environment overrides:
  REPO         GitHub repository in owner/repo format (default: Jeffreyyvdb/MusicHoarder)
  LABELS_FILE  Path to labels manifest JSON file (default: .github/labels.json)
EOF
}

mode=""
if [ "$#" -ne 1 ]; then
  usage >&2
  exit 2
fi

case "$1" in
  --check)
    mode="check"
    ;;
  --apply)
    mode="apply"
    ;;
  -h|--help)
    usage
    exit 0
    ;;
  *)
    echo "error: unknown argument '$1'" >&2
    usage >&2
    exit 2
    ;;
esac

if ! command -v gh >/dev/null 2>&1; then
  echo "error: gh (GitHub CLI) is required on PATH" >&2
  exit 1
fi

if ! command -v jq >/dev/null 2>&1; then
  echo "error: jq is required on PATH" >&2
  exit 1
fi

if [ ! -f "$LABELS_FILE" ]; then
  echo "error: labels file not found: $LABELS_FILE" >&2
  exit 1
fi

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
  echo "error: labels file must be a JSON array of unique {name, color (6 hex chars), description} objects: $LABELS_FILE" >&2
  exit 1
fi

tmp_dir="$(mktemp -d)"
cleanup() {
  if [ -n "$tmp_dir" ] && [ -d "$tmp_dir" ]; then
    rm -rf "$tmp_dir"
  fi
}
trap cleanup EXIT

live_raw="${tmp_dir}/live-raw.json"
gh api \
  --paginate \
  -H "Accept: application/vnd.github+json" \
  -H "X-GitHub-Api-Version: 2022-11-28" \
  "${API_ENDPOINT}?per_page=100" \
  | jq -s 'add // []' > "$live_raw"

rel_file="${LABELS_FILE#"$ROOT"/}"

if [ "$mode" = "check" ]; then
  live_norm="${tmp_dir}/live.json"
  desired_norm="${tmp_dir}/desired.json"

  jq -S '
    map({
      name: .name,
      color: (.color | ascii_downcase),
      description: (.description // "")
    })
    | sort_by(.name | ascii_downcase)
  ' "$LABELS_FILE" > "$desired_norm"

  jq -S --slurpfile desired "$desired_norm" '
    ($desired[0] | map(.name | ascii_downcase)) as $managed
    | map(
        select((.name | ascii_downcase) as $lc | $managed | index($lc) != null)
        | {
            name: .name,
            color: (.color | ascii_downcase),
            description: (.description // "")
          }
      )
    | sort_by(.name | ascii_downcase)
  ' "$live_raw" > "$live_norm"

  if diff -u --label "live:${REPO}#labels" --label "desired:${rel_file}" "$live_norm" "$desired_norm"; then
    echo "managed labels on ${REPO} match ${rel_file} ✓"
    exit 0
  else
    diff_status=$?
    if [ "$diff_status" -eq 1 ]; then
      echo "managed labels on ${REPO} have drifted from ${rel_file} (run with --apply to reconcile)" >&2
    fi
    exit "$diff_status"
  fi
fi

created=0
updated=0
unchanged=0

while IFS= read -r desired_json; do
  name="$(jq -r '.name' <<< "$desired_json")"
  color="$(jq -r '.color | ascii_downcase' <<< "$desired_json")"
  description="$(jq -r '.description' <<< "$desired_json")"

  live_match="$(jq -c --arg lc "${name,,}" '
    map(select((.name | ascii_downcase) == $lc)) | first // empty
  ' "$live_raw")"

  if [ -z "$live_match" ]; then
    jq -n \
      --arg name "$name" \
      --arg color "$color" \
      --arg description "$description" \
      '{name: $name, color: $color, description: $description}' \
      | gh api \
          --method POST \
          -H "Accept: application/vnd.github+json" \
          -H "X-GitHub-Api-Version: 2022-11-28" \
          "$API_ENDPOINT" \
          --input - >/dev/null
    echo "created label '${name}'"
    created=$((created + 1))
    continue
  fi

  live_name="$(jq -r '.name' <<< "$live_match")"
  live_color="$(jq -r '.color | ascii_downcase' <<< "$live_match")"
  live_description="$(jq -r '.description // ""' <<< "$live_match")"

  if [ "$live_name" = "$name" ] && [ "$live_color" = "$color" ] && [ "$live_description" = "$description" ]; then
    unchanged=$((unchanged + 1))
    continue
  fi

  encoded_name="$(jq -rn --arg n "$live_name" '$n | @uri')"
  jq -n \
    --arg new_name "$name" \
    --arg color "$color" \
    --arg description "$description" \
    '{new_name: $new_name, color: $color, description: $description}' \
    | gh api \
        --method PATCH \
        -H "Accept: application/vnd.github+json" \
        -H "X-GitHub-Api-Version: 2022-11-28" \
        "${API_ENDPOINT}/${encoded_name}" \
        --input - >/dev/null
  echo "updated label '${name}'"
  updated=$((updated + 1))
done < <(jq -c '.[]' "$LABELS_FILE")

total=$((created + updated + unchanged))
echo "synced ${total} managed labels on ${REPO} from ${rel_file} (${created} created, ${updated} updated, ${unchanged} unchanged) ✓"
