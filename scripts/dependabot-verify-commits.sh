#!/usr/bin/env bash
#
# Verifies every commit on a Dependabot pull request branch.
#
# Why this exists:
#   `dependabot/fetch-metadata@v3.1.0` only verifies authorship and signature on `commits[0]`.
#   If a human or another actor pushes a second commit (or an unsigned commit) onto a Dependabot
#   branch, checking only `commits[0]` would allow untrusted code to reach auto-merge.
#
# Behavior (fail closed):
#   - Fetches every commit on the PR via the GitHub API (`--paginate --slurp`), or reads a JSON
#     array fixture via `--commits-file` for offline tests.
#   - Fails if the PR has zero commits.
#   - If `--expected-head-sha` is supplied, fails if the last commit's SHA does not match.
#   - Fails if ANY commit on the branch does not have:
#       * `.author.login == "dependabot[bot]"`
#       * `.committer.login == "web-flow"` (GitHub itself): the signature vouches for the committer, so
#         without this anyone who can push could name Dependabot as author and sign with their own key
#       * `.commit.verification.verified == true`
#   - Optionally writes the verified first commit's message to `--output-first-commit-message`
#     for downstream metadata parsing on `workflow_dispatch`.
#
# Usage:
#   bash scripts/dependabot-verify-commits.sh \
#     --repo <owner/repo> \
#     --pr-number <num> \
#     [--expected-head-sha <sha>] \
#     [--output-first-commit-message <file>] \
#     [--commits-file <json>]
set -euo pipefail

REPO=""
PR_NUMBER=""
EXPECTED_HEAD_SHA=""
FIRST_COMMIT_MSG_FILE=""
COMMITS_FILE=""

while [ "$#" -gt 0 ]; do
  case "$1" in
    --repo)
      if [ "$#" -lt 2 ]; then
        echo "error: --repo requires a value" >&2
        exit 2
      fi
      REPO="$2"
      shift 2
      ;;
    --pr-number)
      if [ "$#" -lt 2 ]; then
        echo "error: --pr-number requires a value" >&2
        exit 2
      fi
      PR_NUMBER="$2"
      shift 2
      ;;
    --expected-head-sha)
      if [ "$#" -lt 2 ]; then
        echo "error: --expected-head-sha requires a value" >&2
        exit 2
      fi
      EXPECTED_HEAD_SHA="$2"
      shift 2
      ;;
    --output-first-commit-message)
      if [ "$#" -lt 2 ]; then
        echo "error: --output-first-commit-message requires a file path" >&2
        exit 2
      fi
      FIRST_COMMIT_MSG_FILE="$2"
      shift 2
      ;;
    --commits-file)
      if [ "$#" -lt 2 ]; then
        echo "error: --commits-file requires a file path" >&2
        exit 2
      fi
      COMMITS_FILE="$2"
      shift 2
      ;;
    *)
      echo "error: unknown argument '$1'" >&2
      exit 2
      ;;
  esac
done

if ! command -v jq >/dev/null 2>&1; then
  echo "::error::jq is required on PATH" >&2
  exit 1
fi

commits_json=""
if [ -n "$COMMITS_FILE" ]; then
  if [ ! -s "$COMMITS_FILE" ]; then
    echo "::error::Commits fixture file not found or empty: ${COMMITS_FILE}" >&2
    exit 1
  fi
  commits_json="$(jq -c 'if (type == "array" and length > 0 and (.[0] | type == "array")) then [.[][]] else . end' "$COMMITS_FILE")"
else
  if ! command -v gh >/dev/null 2>&1; then
    echo "::error::gh (GitHub CLI) is required on PATH" >&2
    exit 1
  fi
  if [ -z "$REPO" ] || [[ ! "$PR_NUMBER" =~ ^[1-9][0-9]*$ ]]; then
    echo "::error::--repo and a positive integer --pr-number are required when querying GitHub API." >&2
    exit 2
  fi
  if ! commits_json="$(
    gh api --paginate --slurp \
      -H "Accept: application/vnd.github+json" \
      -H "X-GitHub-Api-Version: 2022-11-28" \
      "repos/${REPO}/pulls/${PR_NUMBER}/commits?per_page=100" \
      | jq -c '[.[][]]'
  )"; then
    echo "::error::Failed to fetch commits for pull request #${PR_NUMBER} on ${REPO}." >&2
    exit 1
  fi
fi

if ! jq -e 'type == "array"' >/dev/null 2>&1 <<<"$commits_json"; then
  echo "::error::Commits payload is not a JSON array; failing closed." >&2
  exit 1
fi

commit_count="$(jq -r 'length' <<<"$commits_json")"
if [ "$commit_count" -eq 0 ]; then
  echo "::error::Pull request has 0 commits; failing closed." >&2
  exit 1
fi

if [ -n "$EXPECTED_HEAD_SHA" ]; then
  last_sha="$(jq -r '.[-1].sha // ""' <<<"$commits_json")"
  if [ "$last_sha" != "$EXPECTED_HEAD_SHA" ]; then
    echo "::error::PR commit list tip (${last_sha:-<empty>}) does not match expected head SHA (${EXPECTED_HEAD_SHA}); failing closed." >&2
    exit 1
  fi
fi

invalid_summary="$(
  jq -r '
    [
      to_entries[]
      | .key as $idx
      | .value as $c
      | ($c.sha // "<missing-sha>") as $sha
      | ($c.author.login // "<null>") as $author
      | ($c.committer.login // "<null>") as $committer
      | ($c.commit.verification.verified == true) as $verified
      | ($c.commit.verification.reason // "<missing>") as $reason
      | select(($sha == "<missing-sha>") or ($author != "dependabot[bot]") or ($committer != "web-flow") or ($verified | not))
      | "commit[\($idx)] \($sha): author=\($author), committer=\($committer), verified=\($verified) (reason=\($reason))"
    ]
    | join("; ")
  ' <<<"$commits_json"
)"

if [ -n "$invalid_summary" ]; then
  echo "::error::Branch-wide Dependabot commit verification failed: ${invalid_summary}" >&2
  exit 1
fi

if [ -n "$FIRST_COMMIT_MSG_FILE" ]; then
  jq -r '.[0].commit.message // ""' <<<"$commits_json" > "$FIRST_COMMIT_MSG_FILE"
fi

echo "Verified all ${commit_count} commit(s) on PR branch are authored by dependabot[bot] and signed by GitHub."
