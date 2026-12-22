# CLAUDE.md

MusicHoarder: an ASP.NET Core API (`MusicHoarder.Api`, EF Core on Postgres), a SvelteKit 3 + Svelte 5 web app (`frontend/`, Bun), a Capacitor app shell that loads the deployed web app (`mobile/`), and an Aspire AppHost. `AGENTS.md` is a symlink to this file.

This repo is public (MIT). Never commit secrets, personal data (emails, hostnames, IPs, deployment URLs) or local planning notes. If unsure whether something is safe to publish, leave it out and ask.

## Commands

```bash
dotnet run --project MusicHoarder.AppHost                       # whole stack; Docker must be running
dotnet test MusicHoarder.Api.Tests/MusicHoarder.Api.Tests.csproj  # in-memory EF; add --filter "FullyQualifiedName~X"
# [PostgresFact] tests skip unless this is set; CI runs them, so run them for anything touching persistence or SQL:
MUSICHOARDER_TEST_POSTGRES="Host=127.0.0.1;Port=5432;Username=postgres;Password=postgres" dotnet test ...
dotnet format whitespace MusicHoarder.slnx --verify-no-changes  # check C# formatting (matches CI)
dotnet format whitespace perf/seed/MusicHoarder.PerfSeed.csproj --verify-no-changes
dotnet format whitespace MusicHoarder.slnx                      # auto-format C# whitespace in place
dotnet format whitespace perf/seed/MusicHoarder.PerfSeed.csproj
cd frontend && bun run check    # svelte-check (app) + tsrs (service worker)
cd frontend && bun run check:sw # tsrs type check for src/service-worker only
cd frontend && bun run lint     # oxfmt --check, oxlint (with this repo's local/* rules), markup checks
cd frontend && bun run format   # oxfmt in place
cd frontend && bun run test     # vitest
ruff check sidecars/spotiflac invariants tools/yetracker-import           # Python lint (matches CI)
ruff format --check sidecars/spotiflac invariants tools/yetracker-import  # Python format check (matches CI)
ruff format sidecars/spotiflac invariants tools/yetracker-import          # auto-format Python in place
mypy sidecars/spotiflac invariants tools/yetracker-import                 # Python type check (matches CI)
python -m unittest discover -s sidecars/spotiflac -p "test_*.py"          # spotiflac sidecar unit tests
pip install -r invariants/requirements.txt                                # Z3 solver for invariants/ proofs
python3 -I invariants/albums/anchor_key.py                                # Z3 album anchor-key proof
python3 -I invariants/audio/catalog_expiry.py                             # Z3 catalog expiry proof
python3 -I invariants/audio/wav_range.py                                  # Z3 WAV range proof
python3 -I invariants/formatters/relative_time_monotone.py                # Z3 relative-time monotonicity proof
python3 -I invariants/player/floor_draw.py                                # Z3 shuffle floor-draw proof (~195s)
cd perf && bun run lint && bun run check && bun run test          # perf format/lint, type check, unit tests
cd perf && bun run format                                         # auto-format perf in place (oxfmt)
cd mobile && bun run lint && bun run check && bun run test        # mobile format/lint, TypeScript/JS check, the offline page's player
cd mobile && bun run format                                       # auto-format mobile in place (oxfmt)
cd mobile/android && ./gradlew :musichoarder-native-audio:lintDebug :app:lintDebug  # Android Lint (after `cd mobile && bun run sync`)
cd mobile/android && ./gradlew :musichoarder-native-audio:testDebugUnitTest  # Android native audio plugin unit tests (run `cd mobile && bun run sync` first)
cd mobile/plugin && xcodebuild test -scheme MusichoarderNativeAudio-Package -destination 'platform=iOS Simulator,name=iPhone 16' CODE_SIGNING_ALLOWED=NO  # iOS widgets' and downloads' shared module unit tests (macOS/Xcode; run `cd mobile && bun install` first)
bash scripts/check-aspire-compose-drift.sh                        # verify generated compose files match AppHost env keys
bash scripts/check-workflow-permissions.sh                        # verify GitHub Actions workflows have read-only/empty top-level permissions and read-only checkouts set persist-credentials: false
bash scripts/check-action-pinning.sh                              # verify GitHub Actions workflows and composite actions pin external uses to commit SHAs
bash scripts/check-dockerfile-pinning.sh                          # verify Dockerfiles pin external FROM, COPY --from=, and RUN --mount=...,from= images to tag@sha256 digests
bash scripts/check-workflow-timeouts.sh                           # verify GitHub Actions jobs declare calibrated timeout-minutes (1-60m)
bash scripts/check-workflow-concurrency.sh                        # verify push-to-main, schedule, and workflow_run workflows avoid unsafe cancel-in-progress and unfiltered shared concurrency groups
bash scripts/check-workflow-cache-isolation.sh                    # verify workflow_dispatch/pull_request_target PR-checkout jobs isolate Buildx, Bun, .NET, actions/cache, setup-action, and Gradle caches, and pull_request workflows do not introduce ungated Buildx, Bun, .NET, pip, or actions/cache writes
bash scripts/test-looping-validate-triage.sh                      # verify Looping triage patch allowlist and artifact validator
bash scripts/lint-shell-and-workflows.sh                          # shellcheck + actionlint + action & Dockerfile pinning + concurrency, cache isolation, triage & budget tests (matches CI)
bash scripts/sync-main-ruleset.sh --check                         # compare live GitHub ruleset 16612368 against .github/rulesets/main.json (read-only; automated by .github/workflows/ruleset-drift.yml)
bash scripts/sync-main-ruleset.sh --apply                         # apply .github/rulesets/main.json to live GitHub ruleset 16612368 (manual maintainer step after PR merges to main)
bash scripts/install-git-hooks.sh                                 # enable local git hooks (sets git config core.hooksPath .githooks)
docker build -f Dockerfile .                                      # validate API image build locally
docker build -f Dockerfile.api-base .                             # validate API base image build locally
docker build -f frontend/Dockerfile ./frontend                    # validate frontend image build locally
docker build -f sidecars/spotiflac/Dockerfile ./sidecars/spotiflac # validate spotiflac sidecar image build locally
```

Local git hooks in `.githooks/` are configured automatically by `dotnet build` (`Directory.Build.props`) and `bun install` in `frontend/`, `mobile/`, or `perf/` via `scripts/install-git-hooks.sh` (or manually via `git config core.hooksPath .githooks`):
- `.githooks/commit-msg` validates Conventional Commit subjects locally on `git commit` (allowing `Merge`, `Revert`, `fixup!`, `squash!`, and `amend!` commits).
- `.githooks/pre-push` runs fast, path-scoped checks before pushing: `scripts/check-aspire-compose-drift.sh` for AppHost/compose changes, `scripts/check-dockerfile-pinning.sh` for Dockerfile changes, targeted `dotnet build` (with `TreatWarningsAsErrors`) and `dotnet format whitespace` for `.NET` changes, `oxfmt`/`oxlint`/`svelte-markup`/`tsrs` for `frontend/` changes, `bun run lint` (`oxfmt --check` + `oxlint`) and `bun run check` for `perf/` and `mobile/` (including `mobile/scripts/prepare-www.mjs`, `mobile/www/*`, and `mobile/test/*`) changes, `ruff`/`mypy` (when on `PATH`) for Python (`*.py` / `pyproject.toml`) changes, `shellcheck` (when on `PATH`) for shell scripts, and `scripts/check-action-pinning.sh`, `scripts/check-workflow-permissions.sh`, `scripts/check-workflow-timeouts.sh`, `scripts/check-workflow-concurrency.sh`, `scripts/check-workflow-cache-isolation.sh`, and `actionlint` (when on `PATH`) for GitHub Actions workflows.
- Pass `--no-verify` to bypass a hook when needed; CI (`.github/workflows/ci.yml` and `.github/workflows/pr-title.yml`) remains the final gate.

Required checks on `main` are `ci-gate` (from `.github/workflows/ci.yml`) and `conventional-commit` (from `.github/workflows/pr-title.yml`). `ci-gate` aggregates and requires `success` from `compose-drift`, `workflow-permissions`, `shell-and-workflow-lint`, `dotnet`, `frontend`, `spotiflac`, `perf`, and path-aware container validation (`docker-changes`, `docker-build`, `docker-builds-gate`). The `invariants` job (`MusicHoarder.Api.Tests/Invariants`, `cd frontend && bun run test:invariants`), `z3-invariants` (`invariants/**/*.py`), and `mobile.yml` are intentionally not required, so a failure there does not block a merge: run them yourself when you touch what they cover (`.github/workflows/release.yml` and `.github/workflows/ios-testflight.yml` enforce the offline player and Android/iOS native unit tests before publishing). Schema changes go through an EF migration under `MusicHoarder.Api/Persistence/Migrations/`.

Both `.github/workflows/ci.yml` and `.github/workflows/pr-title.yml` trigger on `merge_group` so GitHub Merge Queue (`merge_method: "SQUASH"`) validates queued PRs (including Dependabot auto-merge PRs) against the latest `main` before landing, with `docker-changes` resolving `github.event.pull_request.base.sha || github.event.merge_group.base_sha` and `conventional-commit` exiting cleanly on `merge_group` events (PR titles are already validated before entering the queue). GitHub ruleset `16612368` protecting `main` is versioned in `.github/rulesets/main.json`, continuously audited in read-only mode by `.github/workflows/ruleset-drift.yml` (on `push` to `main`, daily `schedule`, and `workflow_dispatch`), and locally checked or applied via `bash scripts/sync-main-ruleset.sh --check` and `bash scripts/sync-main-ruleset.sh --apply` (run `--apply` manually from an authorized maintainer session only after changes adding newly required checks have merged to `main`). To add or rename a required CI job, update `ci-gate`'s `needs` list in `.github/workflows/ci.yml` without editing GitHub repository settings.

## How rules are kept here

Most of this repo's conventions are enforced by tests and lint rules rather than written down: `frontend/oxlint/` (custom rules, config generated by `generate-config.mjs`, never hand-edit `.oxlintrc.json`), the contract and invariant tests under `MusicHoarder.Api.Tests`, and the `*.test.ts` files beside frontend modules. When one fails, its message says what the rule is and why; fix the code rather than the check, unless the change really does alter the rule. .NET warnings fail the build too (`Directory.Build.props`): fix one at its cause, and keep any suppression to a `#pragma` around the one site with the reason beside it. Doc comments at the code site explain the non-obvious parts; read the type you are changing before you change it.

## Commits

Conventional Commits (`feat(scope): ...`, `fix: ...`); they drive the release version. `feat` is minor, `fix` is patch, `chore`/`docs`/`refactor`/`test` release nothing.

## Dependencies

Dependabot (`.github/dependabot.yml`) runs weekly with supply-chain cooldowns across all repository ecosystems: `bun` (`/frontend`, `/mobile`, `/perf`), `nuget` (`/`), `github-actions` (`/`), `docker` (`/`, `/frontend`, `/sidecars/spotiflac`), `pip` (`/sidecars/spotiflac`), and `gradle` (`/mobile/android`, `/mobile/plugin/android`). All non-frontend entries use `chore(deps)` so they do not trigger semantic-release tags.

- Auto-merge (`.github/workflows/dependabot-auto-merge.yml`) is restricted to `/frontend` `bun` patch and minor PRs, where required CI checks gate every merge. Non-frontend `bun` PRs (`/mobile`, `/perf`) and all other ecosystems require manual review and merge (including ungrouped `androidx.media3` major updates, which follow Capacitor's `compileSdk`).
  - To ensure auto-merged commits emit native `push` events on `main` (triggering `CI`, `CodeQL`, `bun-Linux-frontend-*` cache refreshes, and `Build & push (Aspire) -> Dokploy`), the workflow mints a short-lived GitHub App installation token via `actions/create-github-app-token` using Dependabot secrets (`Settings > Secrets and variables > Dependabot`: `AUTO_MERGE_APP_ID` and `AUTO_MERGE_APP_PRIVATE_KEY` — Dependabot secrets rather than Actions secrets, because `on: pull_request` runs triggered by `dependabot[bot]` only receive Dependabot secrets). The GitHub App must use a single-repository installation on `Jeffreyyvdb/MusicHoarder` with only `Contents: Read and write` and `Pull requests: Read and write` permissions (no `Workflows`, `Administration`, or organization-wide access). When either secret is unset, the workflow emits a `::warning::` annotation and falls back to `GITHUB_TOKEN` (which suppresses post-merge `push` workflows).
- `tool-pins` (`.github/workflows/tool-pins.yml`) keeps `yt-dlp` and `deno` pins in `Dockerfile` and `Dockerfile.api-base` current on a single rolling `deps/tool-pins` branch (manual review and merge; never auto-merged). It mints a short-lived GitHub App installation token (`actions/create-github-app-token`) using repository variable `TOOL_PINS_APP_CLIENT_ID` and secret `TOOL_PINS_APP_PRIVATE_KEY` so required checks (`ci-gate`, `conventional-commit`) start automatically; scope the App installation to `Jeffreyyvdb/MusicHoarder` with only `Contents: Read and write` and `Pull requests: Read and write`. When those App credentials are absent, it logs a notice and falls back to `GITHUB_TOKEN`.
- `mornye` in `sidecars/spotiflac/requirements.txt` is ignored by Dependabot and must be bumped manually after live-testing against the extension registry and downloads.
