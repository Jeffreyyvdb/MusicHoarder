#!/usr/bin/env bash
#
# Validates Looping CI triage artifacts (`triage-result.json` and optional `fix.patch`)
# before uploading from `triage` and again before publishing in `publish`.
#
# Usage:
#   bash scripts/looping-validate-triage.sh [--check-apply] <artifact-dir> <report-id>
set -euo pipefail

check_apply=0
if [[ "${1:-}" == "--check-apply" ]]; then
  check_apply=1
  shift
fi

if [[ "$#" -ne 2 ]]; then
  echo "::error::Usage: $0 [--check-apply] <artifact-dir> <report-id>" >&2
  exit 1
fi

artifact_dir="$1"
report_id="$2"

if [[ ! "$report_id" =~ ^lp_[a-z2-9]{10}$ ]]; then
  echo "::error::Invalid report id '${report_id}'." >&2
  exit 1
fi

result_file="${artifact_dir}/triage-result.json"
patch_file="${artifact_dir}/fix.patch"

if [[ ! -f "$result_file" ]]; then
  echo "::error::Missing required triage result file: ${result_file}" >&2
  exit 1
fi

if ! command -v jq >/dev/null 2>&1; then
  echo "::error::jq is required on PATH" >&2
  exit 1
fi

# Reject oversized triage-result.json (> 128 KiB).
result_bytes="$(wc -c < "$result_file" | tr -d '[:space:]')"
if [[ "$result_bytes" -gt 131072 ]]; then
  echo "::error::triage-result.json exceeds maximum allowed size (${result_bytes} > 131072 bytes)." >&2
  exit 1
fi

# Validate JSON syntax and strict schema.
if ! jq -e --arg expected_id "$report_id" '
  def allowed_labels: ["looping", "bug", "enhancement", "ux", "frontend", "backend", "mobile"];
  def conv_commit_re: "^(feat|fix|refactor|perf|chore|docs|test|ci|build|style)(\\([a-z0-9._/-]+\\))?!?: [^\\r\\n]+$";

  type == "object"
  and ((keys - ["reportId", "status", "summary", "issue", "pr"]) | length == 0)
  and (.reportId | type == "string" and . == $expected_id)
  and (.status | type == "string" and (. == "done" or . == "dismissed"))
  and (.summary | type == "string" and (length >= 1) and (length <= 1000))
  and (
    if .status == "done" then
      (.issue | type == "object")
    else
      (.issue == null or (.issue | type == "object"))
    end
  )
  and (
    if (.issue | type == "object") then
      ((.issue | keys) - ["title", "body", "labels", "existingIssueNumber"] | length == 0)
      and (.issue.title | type == "string" and (length >= 1) and (length <= 200) and (test("[\\r\\n]") | not))
      and (.issue.body | type == "string" and (length >= 1) and (length <= 32000))
      and (.issue.labels | type == "array" and (length >= 1) and (length <= 7))
      and (.issue.labels | all(type == "string" and (. as $l | allowed_labels | index($l) != null)))
      and (.issue.labels | index("looping") != null)
      and (
        (.issue | has("existingIssueNumber") | not)
        or .issue.existingIssueNumber == null
        or (.issue.existingIssueNumber | type == "number" and floor == . and . >= 1)
      )
    else
      true
    end
  )
  and (
    (.pr == null)
    or (
      (.pr | type == "object")
      and (((.pr | keys) - ["create", "slug", "title", "body", "commitMessage"]) | length == 0)
      and (.pr.create | type == "boolean")
      and (
        if .pr.create then
          (.pr.slug | type == "string" and (length >= 2) and (length <= 48) and test("^[a-z0-9]+(-[a-z0-9]+)*$"))
          and (.pr.title | type == "string" and (length >= 1) and (length <= 120) and test(conv_commit_re))
          and (.pr.body | type == "string" and (length >= 1) and (length <= 32000))
          and (
            (.pr | has("commitMessage") | not)
            or .pr.commitMessage == null
            or (
              .pr.commitMessage | type == "string"
              and (length >= 1)
              and (length <= 4000)
              and (split("\n")[0] | test(conv_commit_re))
            )
          )
        else
          true
        end
      )
    )
  )
' "$result_file" >/dev/null; then
  echo "::error::triage-result.json failed schema validation." >&2
  exit 1
fi

scan_for_secrets() {
  local target="$1"
  local label="$2"
  local secret_re='(gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|sk-ant-[A-Za-z0-9_-]{10,}|sk-[A-Za-z0-9]{20,}|AKIA[0-9A-Z]{16}|-----BEGIN [A-Z ]*PRIVATE KEY-----|Authorization:[[:space:]]*Bearer[[:space:]]+[A-Za-z0-9._~+/=-]{8,}|eyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,})'

  if grep -Eq "$secret_re" "$target"; then
    echo "::error::Forbidden secret or credential pattern detected in ${label}." >&2
    exit 1
  fi
}

scan_for_secrets "$result_file" "triage-result.json"

pr_create="$(jq -r 'if .pr != null and .pr.create == true then "true" else "false" end' "$result_file")"

validate_patch_path() {
  local raw="$1"
  local p="$raw"

  # Strip surrounding double quotes from git C-quoted paths if present.
  if [[ "$p" == \"*\" && "${#p}" -ge 2 ]]; then
    p="${p#\"}"
    p="${p%\"}"
  fi

  # Ignore /dev/null used for file creation/deletion in unified diffs.
  if [[ "$p" == "/dev/null" ]]; then
    return 0
  fi

  # Strip leading a/ or b/ prefixes from git diff paths.
  p="${p#a/}"
  p="${p#b/}"

  if [[ -z "$p" ]]; then
    echo "::error::fix.patch contains an empty path." >&2
    exit 1
  fi

  if [[ "$p" == /* || "$p" == *".."* ]]; then
    echo "::error::fix.patch contains unsafe path '${p}'." >&2
    exit 1
  fi

  case "$p" in
    frontend/src/*|frontend/static/*|\
    MusicHoarder.Api/*|MusicHoarder.Api.Tests/*|MusicHoarder.ServiceDefaults/*|\
    mobile/www/*|mobile/test/*|sidecars/spotiflac/*)
      ;;
    *)
      echo "::error::fix.patch is not allowed to modify path '${p}' outside allowed application source/test trees." >&2
      exit 1
      ;;
  esac

  local base="${p##*/}"
  if [[ -z "$base" ]]; then
    echo "::error::fix.patch contains an empty filename in path '${p}'." >&2
    exit 1
  fi

  case "$base" in
    *.csproj|*.props|*.targets|\
    Dockerfile|Dockerfile.*|*.Dockerfile|*.dockerignore|\
    package.json|bun.lock|requirements*.txt|pyproject.toml)
      echo "::error::fix.patch is not allowed to modify build, package, or container file '${p}'." >&2
      exit 1
      ;;
  esac
}

validate_patch_mode() {
  local mode="$1"
  case "$mode" in
    100644|100755)
      return 0
      ;;
    *)
      echo "::error::fix.patch contains disallowed file mode '${mode}' (only regular files 100644 and 100755 are allowed)." >&2
      exit 1
      ;;
  esac
}

if [[ -f "$patch_file" && -s "$patch_file" ]]; then
  patch_bytes="$(wc -c < "$patch_file" | tr -d '[:space:]')"
  if [[ "$patch_bytes" -gt 524288 ]]; then
    echo "::error::fix.patch exceeds maximum allowed size (${patch_bytes} > 524288 bytes)." >&2
    exit 1
  fi

  # Git shows a file with a NUL byte as binary, so a text diff that holds one was made by hand. Bash
  # also drops NULs when it reads a line, which would hide a header from the checks below.
  if [[ "$(tr -d '\0' < "$patch_file" | wc -c | tr -d '[:space:]')" != "$patch_bytes" ]]; then
    echo "::error::fix.patch contains NUL bytes (binary content), which is not allowed." >&2
    exit 1
  fi

  scan_for_secrets "$patch_file" "fix.patch"

  # Parse all diff path, mode, and binary headers directly to catch disallowed entries even before git apply.
  saw_header=0
  while IFS= read -r line || [[ -n "$line" ]]; do
    line="${line%$'\r'}"
    if [[ "$line" =~ ^diff\ --git\ ([^[:space:]]+)\ ([^[:space:]]+)$ ]]; then
      saw_header=1
      validate_patch_path "${BASH_REMATCH[1]}"
      validate_patch_path "${BASH_REMATCH[2]}"
    elif [[ "$line" =~ ^(---|\+\+\+)\ (.+)$ ]]; then
      saw_header=1
      header_path="${BASH_REMATCH[2]%%$'\t'*}"
      validate_patch_path "$header_path"
    elif [[ "$line" =~ ^(rename|copy)\ (from|to|old|new)\ (.+)$ ]]; then
      saw_header=1
      validate_patch_path "${BASH_REMATCH[3]}"
    elif [[ "$line" =~ ^(new\ file\ mode|deleted\ file\ mode|old\ mode|new\ mode)\ (.+)$ ]]; then
      validate_patch_mode "${BASH_REMATCH[2]}"
    elif [[ "$line" =~ ^index\ [0-9a-fA-F]+\.\.[0-9a-fA-F]+\ (.+)$ ]]; then
      validate_patch_mode "${BASH_REMATCH[1]}"
    elif [[ "$line" == index\ * && ! "$line" =~ ^index\ [0-9a-fA-F]+\.\.[0-9a-fA-F]+$ ]]; then
      # `git apply` also reads a mode from forms git never writes, such as `index .. 120000`.
      echo "::error::fix.patch contains a malformed index header, which is not allowed." >&2
      exit 1
    elif [[ "$line" =~ ^GIT\ binary\ patch$ || "$line" =~ ^(Binary\ files|Files)\ .+\ differ$ ]]; then
      echo "::error::fix.patch contains a binary diff payload, which is not allowed." >&2
      exit 1
    fi
  done < "$patch_file"

  if [[ "$saw_header" -eq 0 ]]; then
    echo "::error::fix.patch is non-empty but contains no recognizable unified diff headers." >&2
    exit 1
  fi

  # Also verify with git's own diff parser when running inside a git work tree.
  if git rev-parse --is-inside-work-tree >/dev/null 2>&1; then
    numstat_out="$(git apply --numstat "$patch_file")"
    while IFS=$'\t' read -r added deleted diff_path; do
      if [[ -n "$diff_path" ]]; then
        if [[ "$added" == "-" || "$deleted" == "-" ]]; then
          echo "::error::fix.patch contains a binary diff entry for '${diff_path}', which is not allowed." >&2
          exit 1
        fi
        validate_patch_path "$diff_path"
      fi
    done <<< "$numstat_out"

    if [[ "$check_apply" -eq 1 ]]; then
      if ! git apply --check "$patch_file"; then
        echo "::error::fix.patch failed 'git apply --check'." >&2
        exit 1
      fi
    fi
  elif [[ "$check_apply" -eq 1 ]]; then
    echo "::error::--check-apply requires running inside a git repository." >&2
    exit 1
  fi
elif [[ "$pr_create" == "true" ]]; then
  echo "::error::triage-result.json requests PR creation (pr.create == true) but fix.patch is missing or empty." >&2
  exit 1
fi

echo "looping triage artifact validation passed ✓"
