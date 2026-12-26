# Contributing to MusicHoarder

Thanks for your interest in contributing! This guide covers how to get the project
running locally and the conventions we follow.

## Prerequisites

- [.NET 11 SDK](https://dotnet.microsoft.com/download)
- [Docker](https://www.docker.com/) — Aspire provisions PostgreSQL as a container, so it must be running
- [Bun](https://bun.sh/) — frontend toolchain
- Node.js 22 — only needed for the semantic-release step
- `fpcalc` (from `libchromaprint-tools`) — required for audio fingerprinting

## Getting started

```bash
# Run the full stack (Aspire dashboard at https://localhost:17072).
# Provisions PostgreSQL in Docker, starts the API + frontend, auto-applies EF migrations.
dotnet run --project MusicHoarder.AppHost
```

On first run, required values (source/destination directories and optional API
credentials) are modeled as AppHost parameters and prompted in the Aspire dashboard.
To pre-seed them for repeatable boots, set them as AppHost user-secrets:

```bash
dotnet user-secrets set "Parameters:source-directory" "/tmp/musichoarder-source" --project MusicHoarder.AppHost
dotnet user-secrets set "Parameters:destination-directory" "/tmp/musichoarder-dest" --project MusicHoarder.AppHost
```

See [`README.md`](README.md) for the architecture overview and
[`docs/SELF_HOSTING.md`](docs/SELF_HOSTING.md) for the configuration reference.

To start the frontend on its own, find the API port in the Aspire dashboard and run:

```bash
cd frontend && MUSICHOARDER_API_URL=http://localhost:<api-port> PORT=3000 bun run dev
```

## Running checks locally

Please make sure these pass before opening a PR — CI runs the same checks.

```bash
# Aspire compose drift (verifies generated compose files carry AppHost env keys)
bash scripts/check-aspire-compose-drift.sh

# API tests (xUnit, in-memory EF provider — no Postgres/Docker required)
# Release, as in CI: the suite takes about three times as long in Debug
dotnet test MusicHoarder.Api.Tests/MusicHoarder.Api.Tests.csproj -c Release

# Frontend
cd frontend
bun run check   # svelte-check + TypeScript
bun run lint    # oxlint, type-aware
bun run build   # SvelteKit + adapter-node build
```

## Git hooks

Native git hooks live in `.githooks/` and are enabled automatically on your first local `dotnet build` (via `Directory.Build.props`) or `bun install` in `frontend/`, `mobile/`, or `perf/`. To enable them manually:

```bash
bash scripts/install-git-hooks.sh
# Equivalent to: git config core.hooksPath .githooks
```

- **`.githooks/commit-msg`**: checks that your commit subject follows Conventional Commits (matching `.github/workflows/pr-title.yml`), while allowing standard `Merge`, `Revert`, `fixup!`, `squash!`, and `amend!` commits.
- **`.githooks/pre-push`**: runs fast, path-scoped checks before pushing — `scripts/check-aspire-compose-drift.sh` for AppHost/compose edits, targeted `dotnet build` (with `TreatWarningsAsErrors`) and `dotnet format whitespace` for `.NET` edits, `oxfmt`/`oxlint`/`svelte-markup`/`tsrs` for `frontend/` edits, `bun run check` for `perf/` and `mobile/` TypeScript edits, `ruff`/`mypy` (when on `PATH`) for Python edits, `shellcheck` (when on `PATH`) for shell scripts, and `scripts/check-action-pinning.sh`, `scripts/check-workflow-permissions.sh`, `scripts/check-workflow-timeouts.sh`, `scripts/check-workflow-concurrency.sh`, and `actionlint` (when on `PATH`) for GitHub Actions workflow edits.

If you need to bypass a hook temporarily (for example, pushing a WIP branch), pass `--no-verify` to `git commit` or `git push`. CI still runs the full check suite and PR title validation.

## Commit messages

Commit messages **must** follow [Conventional Commits](https://www.conventionalcommits.org/).
They are load-bearing: the whole repo (API and frontend together) is versioned by
semantic-release, and your commit subject decides the release bump.

| Prefix                                              | Release bump      |
| --------------------------------------------------- | ----------------- |
| `fix:` / `fix(scope):`                              | patch (0.0.**X**) |
| `feat:` / `feat(scope):`                            | minor (0.**Y**.0) |
| `feat!:` / any commit with a `BREAKING CHANGE:` foot | major (**X**.0.0) |
| `chore:`, `docs:`, `refactor:`, `test:`, `style:`   | no release        |

## Pull requests

1. Fork the repo and create a branch with a short, descriptive, kebab-case name
   (e.g. `feat/spotify-isrc-matching`, `fix/oauth-redirect`).
2. Make your change, keeping it focused and well-scoped.
3. Ensure the checks above pass.
4. Open a PR with a concise description: summarize the change, note any schema or
   config changes, and link the relevant issue.

## Code conventions

- Follow the patterns already in `MusicHoarder.Api`, `MusicHoarder.AppHost`, and
  `MusicHoarder.ServiceDefaults` — prefer extending them over inventing new ones.
- Schema changes go through an EF Core migration; never ship manual SQL.
- Configuration belongs in the `MusicEnricher` options section, not hardcoded.
- **Never commit secrets, credentials, personal data, or local environment paths.**
  See `SECURITY.md`.

Most conventions are enforced by the lint rules in `frontend/oxlint/` and the tests; a failing
check's message says what the rule is and why.

## Releases and deployment

Deploying and releasing are separate:

- **Every push to `main`** that passes CI and changes something that ships in the images builds the
  `:edge` images and redeploys the maintainer's instance (`aspire-deploy.yml`).
- **Every Monday at 07:00 UTC**, or by hand, `release.yml` cuts one version for the whole repo from
  the week's commits. It publishes the GitHub Release, the `:latest` and semver image tags, and the
  Android and iOS builds.

Each workflow in [`.github/workflows/`](.github/workflows) documents itself in its header.

### Zero-downtime deploys

The production compose file (`MusicHoarder.AppHost/aspire-output/docker-compose.yaml`) starts a new
container and waits for its healthcheck before it stops the old one. This works only when the file
runs as a Docker Swarm stack. Plain `docker compose up` ignores these keys and stops the old
container first.

- In Dokploy, set the service's **Compose Type** to **Docker Stack**.
- Deploy with `--resolve-image always`. Swarm ignores `pull_policy`, so an unchanged tag such as
  `:edge` is not pulled again without it.
- Keep the `traefik.swarm.lbswarm=true` label on both services. Without it, Traefik keeps routing to
  the stopped container for up to 15 seconds, which shows as 502 errors on every deploy.
- A replaced frontend finishes the songs it is sending, for up to ten minutes (`stop_grace_period`).
  When the API is replaced, the frontend asks the new one for the rest of the song.
- The frontend keeps the JavaScript of earlier builds for a week in the `musichoarder-kept-builds`
  volume, so an app that was open before the deploy can still load its views.
- The old version keeps running while the new one migrates the database, so a migration must not
  remove or rename what the old one uses. `MigrationRulesTests` checks this.
- Use Dokploy v0.30.0 or later. Older versions cannot add their domain labels to labels written as a
  YAML map, and the service silently loses its domain.

## License

By contributing, you agree that your contributions will be licensed under the
[MIT License](LICENSE).
