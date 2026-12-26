#!/usr/bin/env bash
#
# Validates the structured verification verdict emitted by the `verify` job in
# `.github/workflows/looping.yml` and, when verification failed, downgrades the
# immutable `triage-output` copy to issue-only before re-validation and publishing.
#
# Usage:
#   bash scripts/looping-apply-verification.sh <artifact-dir> <verification-passed> <failed-checks-json>
set -euo pipefail

if [[ "$#" -ne 3 ]]; then
  echo "::error::Usage: $0 <artifact-dir> <verification-passed> <failed-checks-json>" >&2
  exit 1
fi

artifact_dir="$1"
verification_passed="$2"
failed_checks_json="$3"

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

# Validate failed_checks_json against the strict allowlist of known verification commands.
if ! jq -e '
  def allowed_checks: [
    "bash frontend/scripts/ci-checks.sh",
    "dotnet test MusicHoarder.Api.Tests/MusicHoarder.Api.Tests.csproj -c Release --filter \"FullyQualifiedName!~MusicHoarder.Api.Tests.Invariants\"",
    "bun --cwd mobile run check",
    "bun --cwd mobile run lint",
    "bun --cwd mobile run test",
    "ruff check sidecars/spotiflac",
    "ruff format --check sidecars/spotiflac",
    "mypy sidecars/spotiflac",
    "python -m unittest discover -s sidecars/spotiflac -p \"test_*.py\" -v"
  ];

  type == "array"
  and all(type == "string" and (. as $c | allowed_checks | index($c) != null))
  and ((unique | length) == length)
' <<< "$failed_checks_json" >/dev/null 2>&1; then
  echo "::error::Invalid or unrecognized failed_checks payload from verify job." >&2
  exit 1
fi

failed_count="$(jq -r 'length' <<< "$failed_checks_json")"
pr_create="$(jq -r 'if .pr != null and .pr.create == true then "true" else "false" end' "$result_file")"

case "$verification_passed" in
  true)
    if [[ "$pr_create" != "true" ]]; then
      echo "::error::Unexpected verification_passed='true' when triage-result.json does not request PR creation." >&2
      exit 1
    fi
    if [[ "$failed_count" -ne 0 ]]; then
      echo "::error::Contradictory verification verdict: verification_passed='true' with non-empty failed_checks." >&2
      exit 1
    fi
    echo "verification verdict passed ✓"
    ;;
  false)
    if [[ "$pr_create" != "true" ]]; then
      echo "::error::Unexpected verification_passed='false' when triage-result.json does not request PR creation." >&2
      exit 1
    fi
    if [[ "$failed_count" -lt 1 ]]; then
      echo "::error::Contradictory verification verdict: verification_passed='false' with empty failed_checks." >&2
      exit 1
    fi

    failed_list="$(jq -r 'join(", ")' <<< "$failed_checks_json")"
    echo "::warning::Patch verification failed (${failed_list}); stripping fix.patch and downgrading to issue-only."
    : > "$patch_file"

    note=$'\n\n---\n\n> Automated draft PR was skipped because patch verification failed ('"${failed_list}"').'
    tmp_json="$(mktemp)"
    jq --arg note "$note" '
      .pr = {"create": false}
      | if (.issue | type == "object") then
          .issue.body |= (
            # A later run finds the issue by the line that names the report, so a cut keeps it.
            ([scan("[^\n]*Looping report[^\n]*")] | if length > 0 then "\n\n" + last else "" end) as $report
            | if (length + ($note | length)) > 32000
              then .[0:(32000 - ($note | length) - ($report | length))] + $report
              else . end
            | . + $note
          )
        else
          .
        end
    ' "$result_file" > "$tmp_json"
    mv "$tmp_json" "$result_file"
    echo "verification verdict failed; downgraded triage output to issue-only ✓"
    ;;
  skipped)
    if [[ "$pr_create" != "false" ]]; then
      echo "::error::Verification was skipped even though triage-result.json requests PR creation (pr.create == true)." >&2
      exit 1
    fi
    if [[ "$failed_count" -ne 0 ]]; then
      echo "::error::Contradictory verification verdict: verification_passed='skipped' with non-empty failed_checks." >&2
      exit 1
    fi
    echo "verification skipped for issue-only triage ✓"
    ;;
  *)
    echo "::error::Unrecognized verification_passed verdict '${verification_passed}'." >&2
    exit 1
    ;;
esac
