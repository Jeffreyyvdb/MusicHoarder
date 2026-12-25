#!/usr/bin/env bash
# Regression tests for scripts/check-dockerfile-pinning.sh.
#
# Verifies that unpinned external images in FROM (including self-aliased FROM), COPY --from=,
# and RUN --mount=...,from= are rejected while valid pinned external images, FROM scratch,
# earlier stage aliases (case-insensitive), earlier numeric stage indices, and non-flag command
# arguments continue to pass, and that YTDLP_* / DENO_* tool pin ARGs match across paired
# Dockerfile and Dockerfile.api-base files.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CHECKER="$ROOT/scripts/check-dockerfile-pinning.sh"
DIGEST="sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

passed=0
failed=0

run_case() {
  local name="$1"
  local expected_exit="$2"
  local expected_pattern="$3"
  local content="$4"
  local dockerfile="$tmp_dir/${name}.Dockerfile"
  local output=""
  local status=0

  printf '%s\n' "$content" > "$dockerfile"

  if output="$(bash "$CHECKER" "$dockerfile" 2>&1)"; then
    status=0
  else
    status=$?
  fi

  if [[ "$status" -ne "$expected_exit" ]]; then
    echo "FAIL [$name]: expected exit ${expected_exit}, got ${status}" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi

  if [[ -n "$expected_pattern" && "$output" != *"$expected_pattern"* ]]; then
    echo "FAIL [$name]: output did not contain '${expected_pattern}'" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi

  passed=$((passed + 1))
}

run_dir_case() {
  local name="$1"
  local expected_exit="$2"
  local expected_pattern="$3"
  local dockerfile_content="$4"
  local api_base_content="$5"
  local case_dir="$tmp_dir/${name}"
  local output=""
  local status=0

  mkdir -p "$case_dir"
  printf '%s\n' "$dockerfile_content" > "$case_dir/Dockerfile"
  if [[ -n "$api_base_content" ]]; then
    printf '%s\n' "$api_base_content" > "$case_dir/Dockerfile.api-base"
  fi

  if output="$(bash "$CHECKER" "$case_dir" 2>&1)"; then
    status=0
  else
    status=$?
  fi

  if [[ "$status" -ne "$expected_exit" ]]; then
    echo "FAIL [$name]: expected exit ${expected_exit}, got ${status}" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi

  if [[ -n "$expected_pattern" && "$output" != *"$expected_pattern"* ]]; then
    echo "FAIL [$name]: output did not contain '${expected_pattern}'" >&2
    echo "$output" >&2
    failed=$((failed + 1))
    return
  fi

  passed=$((passed + 1))
}

# --- Cases that MUST fail ---

run_case "unpinned-from" 1 "Unpinned external image 'alpine:latest' in FROM" \
  "FROM alpine:latest"

run_case "tagless-from" 1 "missing a human-readable tag before @sha256:" \
  "FROM alpine@${DIGEST}"

run_case "self-aliased-from" 1 "Unpinned external image 'alpine' in FROM" \
  "FROM alpine AS alpine"

run_case "self-aliased-from-case-insensitive" 1 "Unpinned external image 'Alpine' in FROM" \
  "FROM Alpine AS alpine"

run_case "unpinned-copy-from" 1 "Unpinned external image 'ghcr.io/example/tool:latest' in COPY --from" \
  "FROM alpine:3.20@${DIGEST}
COPY --from=ghcr.io/example/tool:latest /tool /usr/local/bin/tool"

run_case "unpinned-copy-from-quoted-multiline" 1 "Unpinned external image 'alpine:latest' in COPY --from" \
  "FROM alpine:3.20@${DIGEST}
COPY \\
  --link \\
  --from=\"alpine:latest\" \\
  /etc/os-release /tmp/"

run_case "tagless-copy-from" 1 "missing a human-readable tag before @sha256:" \
  "FROM alpine:3.20@${DIGEST}
COPY --from=ghcr.io/example/tool@${DIGEST} /tool /usr/local/bin/tool"

run_case "unpinned-run-mount-from" 1 "Unpinned external image 'alpine:latest' in RUN --mount" \
  "FROM alpine:3.20@${DIGEST}
RUN --mount=type=bind,from=alpine:latest,source=/etc,target=/mnt ls /mnt"

run_case "unpinned-run-second-mount-quoted-multiline" 1 "Unpinned external image 'ghcr.io/example/tool:latest' in RUN --mount" \
  "FROM alpine:3.20@${DIGEST}
RUN --mount=type=cache,target=/root/.cache \\
    --mount=type=bind,from='ghcr.io/example/tool:latest',source=/bin,target=/mnt \\
    /mnt/tool"

run_case "tagless-run-mount-from" 1 "missing a human-readable tag before @sha256:" \
  "FROM alpine:3.20@${DIGEST}
RUN --mount=type=bind,from=alpine@${DIGEST},source=/etc,target=/mnt ls /mnt"

run_case "copy-from-self-numeric-stage" 1 "Unpinned external image '0' in COPY --from" \
  "FROM alpine:3.20@${DIGEST}
COPY --from=0 /etc/os-release /tmp/"

run_case "copy-from-out-of-range-numeric-stage" 1 "Unpinned external image '2' in COPY --from" \
  "FROM alpine:3.20@${DIGEST}
FROM scratch
COPY --from=2 /etc/os-release /tmp/"

run_case "run-mount-out-of-range-numeric-stage" 1 "Unpinned external image '1' in RUN --mount" \
  "FROM alpine:3.20@${DIGEST}
FROM alpine:3.20@${DIGEST}
RUN --mount=type=bind,from=1,source=/etc,target=/mnt ls /mnt"

# --- Cases that MUST pass ---

run_case "valid-internal-stages-and-scratch" 0 "Dockerfile pinning check passed" \
  "FROM --platform=linux/amd64 alpine:3.20@${DIGEST} AS Build
FROM scratch AS Empty
FROM BUILD AS Derived
COPY --link --from=build /a /b
COPY --from=EMPTY /c /d
COPY --from=0 /e /f
COPY --from=1 /g /h
RUN --mount=type=cache,id=bun,target=/root/.bun/install/cache,sharing=locked \\
    --mount=type=bind,from=Build,source=/a,target=/mnt/a \\
    --mount=type=bind,from=0,source=/a,target=/mnt/b \\
    echo ok"

run_case "valid-pinned-external-copy-and-mount" 0 "Dockerfile pinning check passed" \
  "FROM alpine:3.20@${DIGEST}
COPY --from=\"ghcr.io/example/tool:1.2.3@${DIGEST}\" /tool /usr/local/bin/tool
RUN --mount=type=bind,from=\"ghcr.io/example/tool:1.2.3@${DIGEST}\",source=/bin,target=/mnt/bin \\
    # comment inside continuation
    /mnt/bin/tool"

run_case "non-flag-arguments-ignored" 0 "Dockerfile pinning check passed" \
  "FROM alpine:3.20@${DIGEST}
RUN echo --mount=type=bind,from=alpine:latest --from=alpine:latest
RUN -- --mount=type=bind,from=alpine:latest
COPY ./src --from=alpine:latest /dst"

# --- Cross-Dockerfile tool pin parity cases ---

YTDLP_SHA="aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
YTDLP_SHA_OTHER="bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
DENO_SHA="cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
DENO_SHA_OTHER="dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"

VALID_PAIR_FILE="FROM scratch AS ytdlp
ARG YTDLP_VERSION=2026.12.12
ARG YTDLP_SHA256=${YTDLP_SHA}
FROM alpine:3.20@${DIGEST}
ARG DENO_VERSION=v2.9.9
ARG DENO_SHA256=${DENO_SHA}"

run_dir_case "tool-pin-parity-matching" 0 "tool pin ARGs match across 1 Dockerfile / Dockerfile.api-base pair(s)" \
  "$VALID_PAIR_FILE" \
  "$VALID_PAIR_FILE"

run_dir_case "tool-pin-parity-single-dockerfile-skipped" 0 "Dockerfile pinning check passed" \
  "FROM alpine:3.20@${DIGEST}" \
  ""

run_dir_case "tool-pin-parity-ytdlp-version-mismatch" 1 "Tool pin ARG YTDLP_VERSION mismatch" \
  "$VALID_PAIR_FILE" \
  "FROM scratch AS ytdlp
ARG YTDLP_VERSION=2026.12.10
ARG YTDLP_SHA256=${YTDLP_SHA}
FROM alpine:3.20@${DIGEST}
ARG DENO_VERSION=v2.9.9
ARG DENO_SHA256=${DENO_SHA}"

run_dir_case "tool-pin-parity-ytdlp-sha256-mismatch" 1 "Tool pin ARG YTDLP_SHA256 mismatch" \
  "$VALID_PAIR_FILE" \
  "FROM scratch AS ytdlp
ARG YTDLP_VERSION=2026.12.12
ARG YTDLP_SHA256=${YTDLP_SHA_OTHER}
FROM alpine:3.20@${DIGEST}
ARG DENO_VERSION=v2.9.9
ARG DENO_SHA256=${DENO_SHA}"

run_dir_case "tool-pin-parity-deno-version-mismatch" 1 "Tool pin ARG DENO_VERSION mismatch" \
  "$VALID_PAIR_FILE" \
  "FROM scratch AS ytdlp
ARG YTDLP_VERSION=2026.12.12
ARG YTDLP_SHA256=${YTDLP_SHA}
FROM alpine:3.20@${DIGEST}
ARG DENO_VERSION=v2.9.8
ARG DENO_SHA256=${DENO_SHA}"

run_dir_case "tool-pin-parity-deno-sha256-mismatch" 1 "Tool pin ARG DENO_SHA256 mismatch" \
  "$VALID_PAIR_FILE" \
  "FROM scratch AS ytdlp
ARG YTDLP_VERSION=2026.12.12
ARG YTDLP_SHA256=${YTDLP_SHA}
FROM alpine:3.20@${DIGEST}
ARG DENO_VERSION=v2.9.9
ARG DENO_SHA256=${DENO_SHA_OTHER}"

run_dir_case "tool-pin-parity-missing-arg" 1 "Missing required tool pin ARG DENO_SHA256" \
  "$VALID_PAIR_FILE" \
  "FROM scratch AS ytdlp
ARG YTDLP_VERSION=2026.12.12
ARG YTDLP_SHA256=${YTDLP_SHA}
FROM alpine:3.20@${DIGEST}
ARG DENO_VERSION=v2.9.9"

run_dir_case "tool-pin-parity-empty-arg" 1 "Empty tool pin ARG YTDLP_VERSION" \
  "$VALID_PAIR_FILE" \
  "FROM scratch AS ytdlp
ARG YTDLP_VERSION=
ARG YTDLP_SHA256=${YTDLP_SHA}
FROM alpine:3.20@${DIGEST}
ARG DENO_VERSION=v2.9.9
ARG DENO_SHA256=${DENO_SHA}"

if [[ "$failed" -ne 0 ]]; then
  echo "Dockerfile pinning regression tests failed: ${failed} failed, ${passed} passed" >&2
  exit 1
fi

echo "Dockerfile pinning regression tests passed ✓ (${passed} cases)"
