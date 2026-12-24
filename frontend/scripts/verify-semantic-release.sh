#!/usr/bin/env bash
# Validates frontend/.releaserc and installed semantic-release plugins + changelog preset by
# running `npx semantic-release --dry-run --no-ci` against an ephemeral local `main` branch
# with a synthetic `fix:` commit.
#
# Runs completely offline against a temporary local bare remote and a localhost mock GitHub API
# server, so it never requires write tokens, never publishes tags or releases, never mutates the
# working repository, and works safely on fork pull requests with read-only permissions.
#
# Fails if semantic-release exits non-zero, if no release notes are generated, or if the
# generated release notes section omits the synthetic commit entry (catching v9/v10 preset
# mismatches that silently render empty GitHub Release bodies).
set -euo pipefail

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
frontend_dir="$(cd "${script_dir}/.." && pwd)"
repo_root="$(cd "${frontend_dir}/.." && pwd)"

if [[ ! -d "${frontend_dir}/node_modules" ]]; then
  echo "::error::${frontend_dir}/node_modules is missing. Install frontend dependencies first." >&2
  exit 1
fi

if [[ ! -f "${frontend_dir}/.releaserc" ]]; then
  echo "::error::${frontend_dir}/.releaserc not found." >&2
  exit 1
fi

sentinel="verify semantic-release notes generation"
tmpdir="$(mktemp -d)"
mock_pid=""

cleanup() {
  if [[ -n "${mock_pid}" ]]; then
    kill "${mock_pid}" 2>/dev/null || true
    wait "${mock_pid}" 2>/dev/null || true
  fi
  rm -rf "${tmpdir}"
}
trap cleanup EXIT

# Clone the local repo into an ephemeral bare remote and point its `main` branch at the
# workspace's exact HEAD commit (handling detached HEAD checkouts on pull_request events).
head_sha="$(git -C "${repo_root}" rev-parse HEAD)"
bare_remote="${tmpdir}/owner/repo.git"
repo_url="file://${bare_remote}"

git clone --bare --quiet "${repo_root}" "${bare_remote}"
git -C "${bare_remote}" update-ref refs/heads/main "${head_sha}"
git -C "${bare_remote}" symbolic-ref HEAD refs/heads/main

work_dir="${tmpdir}/work"
git clone --quiet "${bare_remote}" "${work_dir}"
git -C "${work_dir}" checkout --quiet main
git -C "${work_dir}" config user.name "semantic-release-dry-run"
git -C "${work_dir}" config user.email "semantic-release-dry-run@users.noreply.github.com"
git -C "${work_dir}" -c commit.gpgsign=false commit --allow-empty --no-verify \
  -m "fix(ci): ${sentinel}" --quiet

# Copy the live workspace config so local uncommitted edits are validated too, and reuse the
# already-installed frontend node_modules.
cp "${frontend_dir}/.releaserc" "${work_dir}/frontend/.releaserc"
cp "${frontend_dir}/package.json" "${work_dir}/frontend/package.json"
ln -s "${frontend_dir}/node_modules" "${work_dir}/frontend/node_modules"

# Start a localhost-only mock GitHub API server so @semantic-release/github's verifyConditions
# runs without needing real GitHub credentials or network access.
port_file="${tmpdir}/mock-github-api.port"
node -e '
  const http = require("node:http");
  const fs = require("node:fs");
  const portFile = process.argv[1];
  const cloneUrl = process.argv[2];
  const server = http.createServer((req, res) => {
    res.setHeader("content-type", "application/json");
    if (req.url && req.url.startsWith("/repos/")) {
      res.end(JSON.stringify({ clone_url: cloneUrl, permissions: { push: true } }));
      return;
    }
    res.statusCode = 404;
    res.end(JSON.stringify({ message: "not found" }));
  });
  server.listen(0, "127.0.0.1", () => {
    fs.writeFileSync(portFile, String(server.address().port));
  });
' "${port_file}" "${repo_url}" &
mock_pid=$!

mock_port=""
for _ in $(seq 1 50); do
  if [[ -s "${port_file}" ]]; then
    mock_port="$(cat "${port_file}")"
    break
  fi
  sleep 0.1
done

if [[ -z "${mock_port}" ]]; then
  echo "::error::Failed to start local mock GitHub API server." >&2
  exit 1
fi

log_file="${tmpdir}/semantic-release-dry-run.log"
echo "Running semantic-release dry-run with Node $(node -v)..."

set +e
(
  cd "${work_dir}/frontend"
  env -u GITHUB_TOKEN -u GH_TOKEN -u GITHUB_ACTION -u GITHUB_ACTIONS \
    GITHUB_TOKEN="dry-run-placeholder-token" \
    GITHUB_API_URL="http://127.0.0.1:${mock_port}" \
    npx --no-install semantic-release --dry-run --no-ci --repository-url "${repo_url}"
) >"${log_file}" 2>&1
sr_exit=$?
set -e

cat "${log_file}"

if [[ "${sr_exit}" -ne 0 ]]; then
  echo "::error::semantic-release --dry-run --no-ci exited with status ${sr_exit}." >&2
  exit "${sr_exit}"
fi

# Strip ANSI escape sequences and inspect ONLY the generated release notes block strictly after
# "Release note for version " so earlier commit-analyzer log lines cannot satisfy the check.
notes_file="${tmpdir}/release-notes.txt"
sed -E 's/\x1B\[[0-9;]*[[:alpha:]]//g' "${log_file}" \
  | awk 'found { print } /Release note for version / { found = 1 }' >"${notes_file}"

if [[ ! -s "${notes_file}" ]]; then
  echo "::error::semantic-release dry-run did not emit a release notes block." >&2
  exit 1
fi

if ! grep -Fq "${sentinel}" "${notes_file}"; then
  echo "::error::Generated release notes omitted the synthetic commit entry ('${sentinel}'). Check @semantic-release/release-notes-generator and conventional-changelog-conventionalcommits compatibility." >&2
  exit 1
fi

echo "semantic-release dry-run verification passed: plugins loaded and release notes contain the synthetic commit entry."
