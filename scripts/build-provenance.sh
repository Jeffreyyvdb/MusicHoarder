#!/usr/bin/env bash
#
# Writes a SLSA v1 provenance predicate for the commit checked out in the working directory, for
# `actions/attest-build-provenance` to sign. Without one the action names GITHUB_SHA, which on a
# `workflow_run` or a release dispatch is the tip of main and not the commit that was built.
#
# GitHub refuses the attestation unless every field of its own predicate is there with the values of the
# run (https://github.com/actions/toolkit/blob/main/packages/attest/src/provenance.ts). So the first
# dependency has to be the run's commit, and the commit that was built follows as the second.
#
# Usage: bash scripts/build-provenance.sh <output-file>
set -euo pipefail

out="${1:?usage: build-provenance.sh <output-file>}"
commit="$(git rev-parse HEAD)"
repo_url="${GITHUB_SERVER_URL}/${GITHUB_REPOSITORY}"
workflow="${GITHUB_WORKFLOW_REF#"${GITHUB_REPOSITORY}"/}"

jq -n \
  --arg commit "$commit" \
  --arg run_commit "$GITHUB_SHA" \
  --arg repo "$repo_url" \
  --arg path "${workflow%@*}" \
  --arg ref "${workflow##*@}" \
  --arg event "$GITHUB_EVENT_NAME" \
  --arg repo_id "$GITHUB_REPOSITORY_ID" \
  --arg owner_id "$GITHUB_REPOSITORY_OWNER_ID" \
  --arg runner "$RUNNER_ENVIRONMENT" \
  --arg builder "${GITHUB_SERVER_URL}/${GITHUB_WORKFLOW_REF}" \
  --arg run "${repo_url}/actions/runs/${GITHUB_RUN_ID}/attempts/${GITHUB_RUN_ATTEMPT}" \
  '{
    buildDefinition: {
      buildType: "https://actions.github.io/buildtypes/workflow/v1",
      externalParameters: { workflow: { ref: $ref, repository: $repo, path: $path } },
      internalParameters: { github: {
        event_name: $event, repository_id: $repo_id, repository_owner_id: $owner_id, runner_environment: $runner
      } },
      resolvedDependencies: [
        { uri: "git+\($repo)@\($ref)", digest: { gitCommit: $run_commit } },
        { uri: "git+\($repo)@\($commit)", digest: { gitCommit: $commit } }
      ]
    },
    runDetails: { builder: { id: $builder }, metadata: { invocationId: $run } }
  }' > "$out"
